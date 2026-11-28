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
