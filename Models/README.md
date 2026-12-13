# Satellite boundary model

The optional neural boundary source is **DexiNed** from the OpenCV Open Source Vision Foundation model repository:

- Model: `edge_detection_dexined_2024sep.onnx`
- Source: https://huggingface.co/opencv/edge_detection_dexined
- Upstream license: MIT (the matching upstream LICENSE file is downloaded into the packaged `Models` directory by the Windows build).
- Expected SHA-256: `a50d01dc8481549c7dedb9eb3e0123b810a016520df75e4669a504609982cdd0`
- Input: BGR 512x512, float32 NCHW, channel means 103.5 / 116.2 / 123.6.
- Output: fused edge probability map.

DexiNed is an edge detector trained on BIPED, not a satellite-specific semantic model. ExpertNormCAD uses it only as an additional source of boundary candidates. It does not classify buildings, roads, vegetation, or other objects; all resulting geometry remains a separate reviewable candidate and is checked alongside classical raster edges and topology validation.

The model is downloaded and hash-verified during the Windows CI package build rather than committed to this source repository.
