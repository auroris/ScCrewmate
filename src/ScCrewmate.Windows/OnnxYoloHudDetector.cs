using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using ScCrewmate.Core;

namespace ScCrewmate.Windows;

/// <summary>
/// DirectML GPU-accelerated YOLO11n HUD marker detector operating on native 1:1 512x512 crops.
/// Uses two separate fixed-batch ONNX sessions (batch=1 moving-locality crop and batch=N full-screen tile sweep)
/// so DirectML compiles static metacommands without dynamic-shape reallocation stalls.
/// </summary>
public sealed class OnnxYoloHudDetector : INeuralHudDetector
{
    public const string DefaultModelFileName = "hud-yolo11n-crop512.onnx";
    private const int DefaultSweepTiles = 12; // 4x3 overlapping 512x512 tiles for 1920x1080
    private static readonly int[] SingleDims = [1, 3, YoloCropHelper.CropSize, YoloCropHelper.CropSize];

    private readonly string _modelPath;
    private readonly float _confidenceFloor;
    private readonly int _deviceId;
    private readonly bool _preferDirectMl;
    private readonly InferenceSession _singleSession;
    private readonly string _inputName;
    private readonly float[] _singleInput = new float[YoloCropHelper.TileFloats];
    private readonly (int Left, int Top)[] _singleOrigin = new (int Left, int Top)[1];

    private InferenceSession? _sweepSession;
    private int _sweepBatchSize;
    private int[] _sweepDims = [];
    private float[] _sweepInput = [];
    private int _cachedWidth, _cachedHeight;
    private (int Left, int Top)[] _cachedTiles = [];
    private bool _disposed;

    public string ProviderName { get; }
    public string ModelPath => _modelPath;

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

        (_singleSession, ProviderName) = CreateSession(_modelPath, batchSize: 1, _deviceId, _preferDirectMl);
        _inputName = _singleSession.InputMetadata.Keys.First();

        EnsureSweepSession(DefaultSweepTiles);
        if (warmUp) WarmUp();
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
                string repoModel = Path.Combine(folder.FullName, "src", "ScCrewmate.Agent", "models", DefaultModelFileName);
                if (File.Exists(repoModel)) return repoModel;

                string trainingOutput = Path.Combine(folder.FullName, "captures", "hud-detector", "yolo_crop512", DefaultModelFileName);
                if (File.Exists(trainingOutput)) return trainingOutput;

                if (File.Exists(Path.Combine(folder.FullName, "ScCrewmate.slnx"))) break;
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
        YoloCropHelper.PackCropNchw(frame, width, origin.Left, origin.Top, _singleInput, batchIndex: 0);
        return RunSession(_singleSession, _singleInput, SingleDims, _singleOrigin, width, height);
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

        EnsureSweepSession(_cachedTiles.Length);
        for (int i = 0; i < _cachedTiles.Length; i++)
            YoloCropHelper.PackCropNchw(frame, width, _cachedTiles[i].Left, _cachedTiles[i].Top, _sweepInput, i);

        return RunSession(_sweepSession!, _sweepInput, _sweepDims, _cachedTiles, width, height);
    }

    private IReadOnlyList<NeuralHudDetection> RunSession(
        InferenceSession session,
        float[] inputBuffer,
        int[] dims,
        ReadOnlySpan<(int Left, int Top)> origins,
        int frameWidth,
        int frameHeight)
    {
        var tensor = new DenseTensor<float>(inputBuffer, dims);
        var inputs = new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) };
        using var results = session.Run(inputs);
        var output = results[0].AsTensor<float>();
        var shape = output.Dimensions;
        if (shape.Length != 3) return [];

        var span = output is DenseTensor<float> dense ? dense.Buffer.Span : output.ToArray();
        return YoloCropHelper.DecodeBatchOutput(
            span,
            batchCount: shape[0],
            channels: shape[1],
            numAnchors: shape[2],
            origins,
            frameWidth,
            frameHeight,
            _confidenceFloor);
    }

    private void EnsureSweepSession(int batchSize)
    {
        if (_sweepSession is not null && _sweepBatchSize == batchSize) return;
        _sweepSession?.Dispose();
        (_sweepSession, _) = CreateSession(_modelPath, batchSize, _deviceId, _preferDirectMl);
        _sweepBatchSize = batchSize;
        _sweepDims = [batchSize, 3, YoloCropHelper.CropSize, YoloCropHelper.CropSize];
        _sweepInput = new float[batchSize * YoloCropHelper.TileFloats];
    }

    private void WarmUp()
    {
        var singleTensor = new DenseTensor<float>(_singleInput, SingleDims);
        var singleInputs = new[] { NamedOnnxValue.CreateFromTensor(_inputName, singleTensor) };
        for (int i = 0; i < 2; i++)
        {
            using var _ = _singleSession.Run(singleInputs);
        }

        if (_sweepSession is not null)
        {
            var sweepTensor = new DenseTensor<float>(_sweepInput, _sweepDims);
            var sweepInputs = new[] { NamedOnnxValue.CreateFromTensor(_inputName, sweepTensor) };
            for (int i = 0; i < 2; i++)
            {
                using var _ = _sweepSession.Run(sweepInputs);
            }
        }
    }

    private static (InferenceSession Session, string Provider) CreateSession(
        string modelPath, int batchSize, int deviceId, bool preferDirectMl)
    {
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
            catch
            {
                // Fall back gracefully to CPU if DirectML cannot initialize on this host.
            }
        }

        using var cpuOptions = BuildBaseOptions(batchSize);
        return (new InferenceSession(modelPath, cpuOptions), "CPU");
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
        _singleSession.Dispose();
        _sweepSession?.Dispose();
    }
}
