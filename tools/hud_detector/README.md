# Offline HUD marker experiment

The experiment reads 1920 × 1080 Star Citizen captures and returns a point and a confidence score for the selected contact’s bearing arrow and four-corner brackets. The selected marker color (red or white) comes from the reviewed session. The arrow search covers both known HUD radii. Brackets can occur anywhere in the frame. The agent continues to read the green firing-solution ring directly from the current game frame.

## Reproduce the run

Use the repository root, the local `captures/` archive and Python 3.12. These were the package versions used on the Windows RTX 4080 SUPER test machine.

```powershell
python -m pip install torch==2.7.1 --index-url https://download.pytorch.org/whl/cu128
python -m pip install numpy==2.3.5 pillow==13.0.0 onnx==1.23.2 onnxruntime-gpu==1.22.0
python tools/hud_detector/train.py
python tools/hud_detector/evaluate.py
```

Training reads the reviewed points in `captures/hud-detector/labels.csv` and the PNG or BGRA recording named in each row. Coordinates are native screenshot pixels from the top left. A `local_negative` marks a specific piece of clutter that the old tracker had accepted. An `absent` label covers a whole frame for one cue. A cue with no review receives no score. The experiment keeps the captures, derived features, model and results in the Git-ignored archive. It runs independently of the game and vJoy.

Training used 332 examples from 11 sessions and recordings, including 84 reviewed false detections. Validation used 32 frames from two other runs to choose the checkpoint and confidence cutoffs. Testing used 97 frames from six separate sources, including a continuous recording, two smaller white-marker HUD runs, and a target-free exterior picture. Training used enlarged red markers with size and color augmentation. The smaller HUD and white marker color occur together in this test set. Most PNGs are the last tracked or first missed frame around an old tracking loss.

## Held-out results

An arrow must point within 12° of the reviewed bearing and lie within 36 pixels of the reviewed radius. A bracket center must land within 24 pixels. An above-threshold prediction on a frame marked absent counts as a false alarm.

| Cue | Correct when visible | False alarms when absent | Correct location below cutoff |
| --- | ---: | ---: | ---: |
| Bearing arrow | 56 / 61 | 5 / 24 | 5 |
| Ship brackets | 4 / 34 | 0 / 9 | 26 |

In held-out sample #32, the original reference point (836, 568) came from a tracker prediction. The midpoint of the four white corners in native frame 493 is (811, 589). With that correction, the frozen model's peak at (808, 592) is 4.2 pixels from the reference and its 0.71 score falls below the 0.82 cutoff.

On the continuous recording, the model located 20 of 20 independently reviewed bearings. The archived heuristic found 16 of those 20. Across all 198 frames the model reported 179 arrows and its longest gap was five frames. The heuristic reported 169 and its longest gap was seven frames. Only the 20 reviewed bearings have position labels.

The model exports to a 183 kB ONNX file. The evaluation compares its output to PyTorch, runs the held-out images through ONNX Runtime, and reports the actual execution provider. Timings start with a decoded RGB image and include pixel preparation and output decoding. The game was closed during measurement.

| Local output in `captures/hud-detector/` | Contents |
| --- | --- |
| `hud-markers.onnx` | Full-frame model with two score maps |
| `results.json` | Counts by HUD style, recording comparison and median / 95th percentile timing |
| `predictions.csv` | Reviewed held-out frames, predicted positions, scores, errors and outcomes |
| `arrow-holdout-*-predictions.csv` | Arrow prediction on every frame of the held-out recording |
| `held-out-examples.jpg` | Crops of false arrows, missed brackets and correct matches. Gold squares mark model peaks, cyan circles mark reviewed locations when a cue is present. |

## Model and HUD rules on the same frames

The second experiment checked all 106 existing positive bracket labels against the original screenshots. It excluded two obscured boxes and added 83 combat frames with a verified absence of the selected-color arrow to training. Each model input has two channels. One keeps the strength of the selected HUD color (red or white), and one keeps grayscale detail so the model can see the surrounding cockpit. Training preserves thin colored strokes by taking the strongest color response in each 2 × 2 pixel block.

The comparison chose confidence cutoffs on 109 reviewed frames from six flight runs and one target-free exterior scene, giving each source equal weight per cue. The earlier experiment's scored PNG runs served as development data here. Two previously unused runs were reserved for the final test. The model, cutoffs and run assignments were frozen before annotating the final frames. The test replayed all 214 saved frames chronologically and scored both cues on 64 of them. The smaller white HUD supplied all 30 visible bracket boxes. The enlarged red HUD supplied 32 of the 34 visible arrows. Both runs saved pairs around tracking losses, so the counts describe difficult reacquisition frames.

| Detector | Correct bearing / 34 visible | False arrow / 30 absent | Correct box center / 30 visible | False box / 34 absent |
| --- | ---: | ---: | ---: | ---: |
| Existing C# HUD rules | 11 | 0 | 23 | 0 |
| Retrained model | 25 | 6 | 26 | 16 |
| Retrained model with HUD rules | 14 | 0 | 28 | 8 |

The combined detector gives measured brackets priority. It accepts a model bracket score down to 0.28 when the four corners confirm the position within 24 pixels. At 0.51 it can also accept a position from the model alone if the sight is visible and the HUD reader has no arrow. That fallback produced all five extra correct boxes, all eight false boxes and two misplaced centers on visible ships. A follow-up requiring corner confirmation at every score recovered 23 of 30 boxes with zero false or misplaced positions.

New model bearings must score at least 0.58, lie on the detected sight's arrow radius, and agree across two consecutive frames. The reader resets across missing frames or a gap over 150 ms. On the 18 visible arrows with an adjacent predecessor, the combined detector found 14 and the HUD rules found 11. In a follow-up on these same runs, the **earlier model** using the sight radius produced 30 correct single-frame bearing proposals out of 34 with zero false alerts. Two-frame confirmation with the existing bracket rules yielded 16 of 34 overall and 16 of 18 when a preceding frame was available. On the separate 198-frame continuous recording, that combination found 18 of 20 reviewed bearings, compared with 16 of 20 for the retrained hybrid.

From the repository root, use the local archive and the .NET 11 SDK on Windows. The first two Python commands below train and calibrate the comparison. To replay the already frozen model, build the reader and run the last two commands.

```powershell
dotnet build tools/hud_detector/Replay/HudReplay.csproj -c Release
python tools/hud_detector/train.py --manifest captures/hud-detector/comparison/development-labels.csv
python tools/hud_detector/compare.py validation
python tools/hud_detector/compare.py test
python tools/hud_detector/compare.py sequence
```

The local `captures/hud-detector/comparison/` directory holds the split in `protocol.json`, the reviewed annotations in `development-labels.csv` and `final-labels.csv`, and the frozen cutoffs and ONNX hash in `frozen.json`. Inspect `test-predictions.csv` for per-frame decisions, `blind-examples.png` for representative screenshots and `test-results.json` for results by run and by availability of a preceding frame. `previous-model-check.py` reproduces the earlier-model follow-up.

### GPU preprocessing

On the RTX 4080 SUPER, moving the same grayscale and selected-color calculations to the GPU and passing their output directly to ONNX Runtime reduced median time from 28.07 to 2.54 ms. A repeat measured 35.41 and 2.76 ms respectively. Each pass used 64 warmed measurements on 16 red and white screenshots. Both paths produced identical input bytes and marker coordinates. Timing starts with decoded 1920 × 1080 BGRA pixels in CPU memory and ends with the two points back on the CPU. Game capture, the C# HUD reader and rendering load are outside that measurement. The benchmark and measurements are in `captures/hud-detector/preprocessing-comparison.py` and `preprocessing-comparison.json`.

## Bracket recovery across consecutive frames

This retrospective experiment uses the existing HUD reader, the frozen comparison model's bracket proposal, and the original selected-color corner strokes. The replay checks the size, rotation and motion of the rectangle across adjacent frames. Three corners in the first frame can establish its shape. Two corners on one side in the next frame can locate its new center if the observed corners across the pair cover all four positions. Conflicting centers cause the tracker to withhold a position. The last variant also searches a native-resolution window projected from the last two measured HUD boxes for up to 150 ms. Every added position needs matching pixels in the current screenshot.

| Reviewed captures | Visible boxes | HUD rules | Shared diagonal | Also match a side | Also search at predicted position |
| --- | ---: | ---: | ---: | ---: | ---: |
| Two previously scored runs, including 52 additional white-HUD frames | 82 | 46 | 47 | 48 | 48 |
| Continuous red recording, frames 1–16 and 175–198 | 40 | 10 | 14 | 14 | 15 |
| Previously annotated calibration frames | 48 | 12 | 13 | 14 | 14 |

The 34 reviewed bracket-absent frames from the two scored runs and 14 from calibration produced zero false boxes for all variants. Every reported center on reviewed visible boxes was within 24 pixels. The final variant had 24 reviewed transitions immediately following a correct position in the two runs and 14 in the continuous recording, with zero jumps to a wrong position in either. The two scored runs contain mostly pairs saved at historical losses. The continuous recording contributed arrow labels in training and provides a timing check. These figures describe previously seen runs.

White frames 52–53 supplied the example used to develop side matching. The box moved 54 pixels and the new reader found it on frame 53 after 51.081 ms. In a separate burst starting at frame 686, the first correct position arrived after 50.753 ms, compared with 100.033 ms using existing HUD rules. The two observed losses after lock in that white run both occurred on the last saved frame of a burst, so their recovery times are unknown. On the continuous red recording, the projected search maintained a correct position through frame 192, where the HUD rules lost it for 48.713 ms. Both readers took 48.172 ms to recover after frame 194.

The reader replays all available frames in order, resets across capture gaps and scores only annotated positions. An initial miss starts at the first reviewed visible frame in a burst. A loss after lock starts at the first miss immediately after a reviewed correct position. Each method is timed from the same baseline event, and a blank recovery time means the reviewed footage ended before a recovery was observed.

```powershell
dotnet build tools/hud_detector/Replay/HudReplay.csproj -c Release
python tools/hud_detector/temporal.py
```

Use the archive and Python environment from the model comparison. In `captures/hud-detector/temporal/`, `*-motion-events.csv` contains paired times, `*-motion-frames.csv` records the geometry supporting each decision and `white-corner-recovery.png` shows the moving box on frames 52–53. The separate calibration audit visually checked all 12 added boxes and their surrounding bursts, selected because the methods differed. Those examples illustrate both red and white corners and are excluded from the table's calibration counts unless they already had labels.

## Full archive replay

The local `captures/regression/corpus-input.jsonl` lists the saved gameplay frames used for the partial-corner comparison. It includes the run screenshots with their capture times, the two native recordings and the full-resolution diagnostic snapshots. Standalone snapshots start a fresh track. The regression input, results, images and recordings all live under the Git-ignored `captures/` directory.

Ordinary replay defaults to the live hybrid tracker. It loads the bundled YOLO model once and resets the track at capture gaps. To compare hybrid and rules on the same frames, run both commands.

```powershell
dotnet run --project tools/hud_detector/Replay/HudReplay.csproj -c Release -- captures captures/regression/corpus-input.jsonl captures/regression/current.jsonl
dotnet run --project tools/hud_detector/Replay/HudReplay.csproj -c Release -- captures captures/regression/corpus-input.jsonl captures/regression/rules.jsonl --detector rules
```

`--detector yolo` selects the live YOLO-only mode. Use `--model <path>` to supply a different ONNX model for hybrid or YOLO. Both modes require a loadable model. Replay prints the model path and execution provider at startup. Every output row records the selected `Detector` and whether the returned cue came from YOLO (`NeuralDetection`). The `--corners` feature export defaults to rules.

Use `captures/regression/partial-corners-reviewed.csv` for the seven visually reviewed box centers and the tracer-over-chat control. The full replay also includes frames without position annotations. The HUD unit tests use the separate `captures/fixtures/` crops.

## Retraining the YOLO crop model without regressions

The bundled `src/StarCitizen.Crewmate.Agent/models/hud-yolo11n-crop512.onnx` (SHA-256 `8c293f5c6fca…`) is the output of `yolo/train_native_crop_v4.py`, renamed from `hud-yolo11n-crop512-v4.onnx` and given a uint8 input.

`yolo/uint8_input.py` gives a model that input. The Ultralytics export takes float32 RGB in 0..1. The script adds a cast and a multiply by 1/255 in front of the first layer and changes no weights, so it returns the same detections, bit for bit, on four times smaller input. `train_native_crop_v4.py` runs it after export. For an older export, run `python tools/hud_detector/yolo/uint8_input.py <model.onnx>`. The agent and `curation/gate.py` read the input type and accept either kind of model.

The v2 script trains on two kinds of label:

- **Reviewed labels.** Hand-reviewed points from `captures/hud-detector/comparison/development-labels.csv` (`train` split; `validation` picks the checkpoint).
- **Pseudo-labels.** Mined from four hard-coded runs by reading each run's `-diag.jsonl`:
  - box centres the rules reader measured (`960 + sx + tx`, `540 + sy + ty`, never a YOLO-supplied cue);
  - arrows snapped from red pixels along the logged bearing;
  - red traverse-limit bars and idle cockpit crops as hard negatives.

  The miner only sees PNGs named in the diag `shot` field, so it never uses the `tracked` half of a loss pair.

The scripts in `curation/` turn the whole capture archive into a deduplicated training manifest and keep a frozen regression set out of training. The workflow has four steps.

```powershell
# 1. Index every run PNG with its CSV/diag fields, SHA-256 and a 256-bit difference hash (incremental).
python tools/hud_detector/curation/index_runs.py
# 2. Pick a balanced, deduplicated training manifest that excludes the regression set.
python tools/hud_detector/curation/curate.py
# 3. Train from the manifest instead of the hard-coded runs (add --prepare-only to inspect the crops first).
python tools/hud_detector/yolo/train_native_crop_v2.py --frames-manifest captures/datasets/train-manifest.csv --out captures/hud-detector/yolo_crop512_v3
# 4. Gate the new model against the committed one; exit code 1 means a regression.
python tools/hud_detector/curation/gate.py --candidate captures/hud-detector/yolo_crop512_v3/hud-yolo11n-crop512-v2.onnx
```

Run the scripts with the repository's `.venv` (Python 3.12 with numpy, Pillow, OpenCV, onnxruntime-gpu, torch and ultralytics). Generated files go to the Git-ignored `captures/datasets/`. The only committed output is `tools/hud_detector/regression_set.json`.

### Index

The index has one row per PNG. Each row records:

- the capture category from the file name (`acquired`, `tracked`, `lost`, `combat`, `idle`, `unseen` or `jump`);
- the ring, cue, sight scale, marker colour, YOLO flag and limit flag for that frame;
- the distance to the nearest frame where YOLO supplied the cue;
- any reviewed label;
- the file's SHA-256 and difference hash.

Runs logged before the diagnostic JSONL existed carry no sight scale unless `common.KNOWN_RUN_SCALES` lists them.

### Curate

The curator gives each frame the role the v2 miner would give it, with two stricter rules:

- frames whose cue came from YOLO are skipped, because their labels would be circular;
- `jump` frames, where the stick stepped sharply between two box readings, are skipped because they are often misreads.

It then strips anything that could leak into evaluation:

- every frozen frame and the frames within its guard band (30 frames by default);
- near-duplicates of frozen frames;
- the hold-out runs;
- every run used by reviewed validation, sequence or test labels.

Within each stratum (role × category × sight scale × colour), it takes the hardest frames first. Hard frames are lost, acquired and jump frames, frames next to a YOLO fallback, traverse-limit, temporal and continued boxes, and any frames where two `HudReplay` outputs passed with `--replay` disagree. It skips byte duplicates, frames closer than `--min-gap`, and near-duplicates that carry the same label. It caps each stratum (`--cap`, default 120) and each run's share of it (`--run-share`, default 0.5). `train-manifest.summary.json` records what was kept and why the rest was dropped.

### Regression set

`curation/regression_set.py` maintains the frozen set in two parts:

- **Reviewed frames.** The existing benchmark: the `test`, `validation` and `sequence` labels, plus anything you add.
- **Pseudo frames.** A stratified sample from runs the committed model never trained on. It leaves out traverse-limit, temporal-box and continued-box readings. Idle negatives come only from `idle` captures with no YOLO detection within 30 frames.

The JSON stores each image's SHA-256, difference hash and labels, and hard-links the image into `captures/datasets/regression-set/images/`, so the set survives a cleanup of `captures/runs`. Its commands:

- `freeze --extend` adds frames from new runs without changing existing entries.
- `add --labels review.csv --reason "…"` adds reviewed hard cases. The CSV uses the `development-labels.csv` columns.
- `export-review` writes `review.csv` and numbered contact sheets for checking pseudo labels. Edit the CSV and feed it back with `add`, which marks those frames as reviewed.
- `remove --ids …` drops unusable frames.
- `verify` re-links any missing images and fails if one is gone.

Pseudo labels inherit the rules reader's mistakes. A pseudo "absent" frame in particular can hide a box the reader missed, so review them before relying on those strata.

### Gate

`curation/gate.py` runs the 12-tile native sweep from `yolo/evaluate_native_crop.py` with both models on every frozen frame, at the production acquire thresholds read from `TurretHud.Yolo.cs`. The agent drops arrows whenever brackets pass their threshold, and the gate does the same. It scores each frame with `compare.classify`: an arrow within 12° and 36 px, a bracket centre within 24 px.

Results are reported per stratum: the source × cue strata, plus splits by split, scale, colour and category. A stratum fails when, beyond `max(1, 3 %)`, the candidate does any of the following compared with the baseline:

- finds fewer markers;
- misplaces more;
- raises more false alarms;
- has a median centre error more than 3 px (brackets) or 2° (arrows) higher.

False alarms on pseudo-absent frames are reported but fail only with `--pseudo-absent-fails`.

The report goes to `captures/datasets/gate/gate-<candidate>-vs-<baseline>.json`. It holds both models' SHA-256, the regression-set digest and every changed outcome, and a line is appended to `history.jsonl`. Detections are cached per model hash. `train_native_crop_v2.py` writes `provenance.json` beside the ONNX file, with the manifest hash, the regression digest and the ONNX hash.
