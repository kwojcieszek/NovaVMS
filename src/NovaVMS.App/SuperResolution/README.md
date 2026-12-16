# FSRCNN ×2 zoom preview

NovaVMS runs FSRCNN locally on the zoomed region using ONNX Runtime. It uses DirectML on Windows when
available and falls back to CPU. Click the selected button again to compare the unfiltered video.
The reconstruction can introduce false detail.

[FSRCNN TensorFlow](https://github.com/Saafke/FSRCNN_Tensorflow) supplies the FSRCNN_x2.pb weights.
The bundled ONNX conversion applies learned upscaling to luminance and bilinear interpolation to chroma.
The corresponding license is included in this directory.

Large crops are area-averaged to at most 640 pixels on the longer side before inference to bound latency
and memory. The 2× multiplier refers to the model input. A smaller selection retains more source detail.
Incoming frames are skipped while inference is busy to avoid accumulating latency.

Normal builds and playback require no Python or model downloads. To regenerate FSRCNN.onnx, install
Python 3.13, PyTorch 2.15, NumPy, TensorBoard, ONNX 1.23 and ONNX Runtime in a development environment.
From a scratch directory run `python <repository>/build/export_zoom_models.py`. The exporter checks
the download's SHA-256 and compares ONNX output with PyTorch on another input size.
