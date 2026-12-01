using Microsoft.ML.OnnxRuntime;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Windows;

/// <summary>
/// DirectML GPU-accelerated YOLO11n HUD marker detector operating on native 1:1 512x512 crops.
/// Uses separate fixed-batch ONNX sessions (batch=1 moving-locality crop and batch=N full-screen tile sweep)
/// so DirectML compiles static metacommands without dynamic-shape reallocation stalls. A model with a uint8 input
/// (scaled by 1/255 in its graph) gets RGB bytes, a quarter of the float32 input; any other model gets float32.
/// </summary>
public sealed class OnnxYoloHudDetector : INeuralHudDetector
{
    public const string DefaultModelFileName = "hud-yolo11n-crop512.onnx";
    private const int DefaultSweepTiles = 12; // 4x3 overlapping 512x512 tiles for 1920x1080
    // A resized game window can need another tile count. Keep a few sweep sessions rather than recompiling on every change.
    private const int MaxSweepSessions = 3;

    private readonly string _modelPath;
    private readonly float _confidenceFloor;
    private readonly int _deviceId;
    private readonly bool _preferDirectMl;
    private readonly Runner _single;
    private readonly (int Left, int Top)[] _singleOrigin = new (int Left, int Top)[1];
    private readonly List<Runner> _sweeps = [];

    private int _cachedWidth, _cachedHeight;
    private (int Left, int Top)[] _cachedTiles = [];
    private bool _disposed;

    public string ProviderName { get; }
    public string ModelPath => _modelPath;
    /// <summary>True when the model takes uint8 pixels rather than float32 in 0..1.</summary>
    public bool ByteInput => _single.ByteInput;

    public OnnxYoloHudDetector(
        string modelPath,
        float confidenceFloor = YoloCropHelper.DefaultConfidenceFloor,
        int deviceId = 0,
        bool preferDirectMl = true,
        bool warmUp = true)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"YOLO ONNX model not found: {modelPath}", modelPath);

        _modelPath = Path.GetFullPath(modelPath);
        _confidenceFloor = confidenceFloor;
        _deviceId = deviceId;
        _preferDirectMl = preferDirectMl;

        string provider;
        (_single, provider) = CreateRunner(batchSize: 1);
        ProviderName = provider;
        var sweep = SweepRunner(DefaultSweepTiles);
        if (warmUp)
        {
            _single.Run();
            sweep.Run();
        }
    }

    /// <summary>
    /// Searches standard locations for <see cref="DefaultModelFileName"/> (bundled under models/ next to the executable,
    /// directly beside the executable, or under the repo's agent models / local training output directories).
    /// </summary>
    public static string? FindDefaultModelPath()
    {
        string inOutputModels = Path.Combine(AppContext.BaseDirectory, "models", DefaultModelFileName);
        if (File.Exists(inOutputModels)) return inOutputModels;

        string besideExe = Path.Combine(AppContext.BaseDirectory, DefaultModelFileName);
        if (File.Exists(besideExe)) return besideExe;

        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent)
            {
                string repoModel = Path.Combine(folder.FullName, "src", "StarCitizen.Crewmate.Agent", "models", DefaultModelFileName);
                if (File.Exists(repoModel)) return repoModel;

                string trainingOutput = Path.Combine(folder.FullName, "captures", "hud-detector", "yolo_crop512", DefaultModelFileName);
                if (File.Exists(trainingOutput)) return trainingOutput;

                if (File.Exists(Path.Combine(folder.FullName, "StarCitizen.Crewmate.slnx"))) break;
            }
        }
        return null;
    }

    public IReadOnlyList<NeuralHudDetection> DetectCrop(ReadOnlySpan<int> frame, int width, int height, double centerX, double centerY)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width < YoloCropHelper.CropSize || height < YoloCropHelper.CropSize) return [];

        var origin = YoloCropHelper.ComputeCropOrigin(width, height, centerX, centerY);
        _singleOrigin[0] = origin;
        _single.Pack(frame, width, origin.Left, origin.Top, batchIndex: 0);
        return Decode(_single, _singleOrigin, width, height);
    }

    public IReadOnlyList<NeuralHudDetection> DetectFullScreen(ReadOnlySpan<int> frame, int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width < YoloCropHelper.CropSize || height < YoloCropHelper.CropSize) return [];

        if (width != _cachedWidth || height != _cachedHeight)
        {
            _cachedTiles = YoloCropHelper.ComputeSweepTiles(width, height);
            _cachedWidth = width;
            _cachedHeight = height;
        }

        if (_cachedTiles.Length == 1)
            return DetectCrop(frame, width, height, width * 0.5, height * 0.5);

        var sweep = SweepRunner(_cachedTiles.Length);
        for (int i = 0; i < _cachedTiles.Length; i++)
            sweep.Pack(frame, width, _cachedTiles[i].Left, _cachedTiles[i].Top, i);

        return Decode(sweep, _cachedTiles, width, height);
    }

    private IReadOnlyList<NeuralHudDetection> Decode(Runner runner, ReadOnlySpan<(int Left, int Top)> origins, int frameWidth, int frameHeight)
    {
        runner.Run();
        var shape = runner.OutputShape;
        if (shape.Length != 3) return [];
        return YoloCropHelper.DecodeBatchOutput(
            runner.Output,
            batchCount: (int)shape[0],
            channels: (int)shape[1],
            numAnchors: (int)shape[2],
            origins,
            frameWidth,
            frameHeight,
            _confidenceFloor);
    }

    private Runner SweepRunner(int batchSize)
    {
        foreach (var existing in _sweeps)
            if (existing.BatchSize == batchSize) return existing;
        if (_sweeps.Count >= MaxSweepSessions)
        {
            _sweeps[0].Dispose();
            _sweeps.RemoveAt(0);
        }
        // Creating a runner makes its first run, which compiles the DirectML graph, so a later sweep at this
        // tile count never pays that again. Keeping the session avoids a recompile when the window size flips back.
        var (runner, _) = CreateRunner(batchSize);
        _sweeps.Add(runner);
        return runner;
    }

    private (Runner Runner, string Provider) CreateRunner(int batchSize)
    {
        var (session, provider) = CreateSession(_modelPath, batchSize, _deviceId, _preferDirectMl);
        try
        {
            return (new Runner(session, batchSize), provider);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static (InferenceSession Session, string Provider) CreateSession(
        string modelPath, int batchSize, int deviceId, bool preferDirectMl)
    {
        string? directMlFailure = null;
        if (preferDirectMl)
        {
            try
            {
                using var dmlOptions = BuildBaseOptions(batchSize);
                // Required by ONNX Runtime DirectML to avoid graph-level CPU memory pattern conflicts.
                dmlOptions.EnableMemoryPattern = false;
                dmlOptions.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                dmlOptions.AppendExecutionProvider_DML(deviceId);
                return (new InferenceSession(modelPath, dmlOptions), $"DirectML GPU #{deviceId}");
            }
            catch (Exception error)
            {
                // Fall back to the CPU, and say why: the CPU sweep is several times slower.
                directMlFailure = error.Message;
            }
        }

        using var cpuOptions = BuildBaseOptions(batchSize);
        return (new InferenceSession(modelPath, cpuOptions), directMlFailure is null ? "CPU" : $"CPU (DirectML failed: {directMlFailure})");
    }

    private static SessionOptions BuildBaseOptions(int batchSize)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        // Fix symbolic dimensions so DirectML compiles static GPU metacommands once per session.
        options.AddFreeDimensionOverrideByName("batch", batchSize);
        options.AddFreeDimensionOverrideByName("height", YoloCropHelper.CropSize);
        options.AddFreeDimensionOverrideByName("width", YoloCropHelper.CropSize);
        return options;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _single.Dispose();
        foreach (var sweep in _sweeps) sweep.Dispose();
        _sweeps.Clear();
    }

    /// <summary>
    /// One fixed-batch session with its input and output tensors bound once to managed buffers, so a run
    /// allocates no tensors, named values or result collections.
    /// </summary>
    private sealed class Runner : IDisposable
    {
        private readonly InferenceSession _session;
        private readonly RunOptions _options = new();
        private readonly string[] _inputNames, _outputNames;
        private readonly OrtValue[] _inputs, _outputs;

        private readonly float[]? _floatInput;
        private readonly byte[]? _byteInput;

        public int BatchSize { get; }
        public bool ByteInput => _byteInput is not null;
        public float[] Output { get; }
        public long[] OutputShape { get; }

        public Runner(InferenceSession session, int batchSize)
        {
            _session = session;
            BatchSize = batchSize;
            _inputNames = [session.InputMetadata.Keys.First()];
            _outputNames = [session.OutputMetadata.Keys.First()];
            long[] inputShape = [batchSize, 3, YoloCropHelper.CropSize, YoloCropHelper.CropSize];
            int inputLength = batchSize * YoloCropHelper.TileFloats;
            if (session.InputMetadata[_inputNames[0]].ElementDataType == Microsoft.ML.OnnxRuntime.Tensors.TensorElementType.UInt8)
            {
                _byteInput = new byte[inputLength];
                _inputs = [OrtValue.CreateTensorValueFromMemory(_byteInput, inputShape)];
            }
            else
            {
                _floatInput = new float[inputLength];
                _inputs = [OrtValue.CreateTensorValueFromMemory(_floatInput, inputShape)];
            }
            try
            {
                // Learn the output layout from one run, then bind a buffer of that shape for every later run.
                using (var probe = session.Run(_options, _inputNames, _inputs, _outputNames))
                    OutputShape = probe[0].GetTensorTypeAndShape().Shape;
                long count = 1;
                foreach (long dimension in OutputShape) count *= dimension;
                Output = new float[count];
                _outputs = [OrtValue.CreateTensorValueFromMemory(Output, OutputShape)];
            }
            catch
            {
                _inputs[0].Dispose();
                _options.Dispose();
                throw;
            }
        }

        public void Pack(ReadOnlySpan<int> frame, int width, int left, int top, int batchIndex)
        {
            if (_byteInput is not null) YoloCropHelper.PackCropNchw(frame, width, left, top, _byteInput, batchIndex);
            else YoloCropHelper.PackCropNchw(frame, width, left, top, _floatInput!, batchIndex);
        }

        public void Run() => _session.Run(_options, _inputNames, _inputs, _outputNames, _outputs);

        public void Dispose()
        {
            _session.Dispose();
            _inputs[0].Dispose();
            _outputs[0].Dispose();
            _options.Dispose();
        }
    }
}
