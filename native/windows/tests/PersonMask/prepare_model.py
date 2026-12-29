"""Reproduce Viora's Windows ML asset from the upstream PP-HumanSeg FP32 file.

Run prepare_model.py /path/to/human_segmentation_pphumanseg_2023mar.onnx
with numpy, onnx and onnxruntime installed. This is offline maintainer tooling.
The pinned upstream URL and license accompany the packaged model.
"""
import hashlib
import sys
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
from onnx import helper, numpy_helper

source = Path(sys.argv[1]).read_bytes()
if hashlib.sha256(source).hexdigest() != "552d8a984054e59b5d773d24b9b12022b22046ceb2bbc4c9aaeaceb36a9ddf24":
    raise ValueError("Expected OpenCV Zoo PP-HumanSeg March 2023 FP32")
model = onnx.load_model_from_string(source)
graph = model.graph
sizes = {info.name: info.type.tensor_type.shape.dim[-1].dim_value for info in graph.value_info}
weights = {tensor.name: tensor for tensor in graph.initializer}
nodes = []
for node in graph.node:
    if node.op_type != "Resize":
        nodes.append(node)
        continue
    # Windows 10 build 19041 supports opset 9. Reproduce the fixed-size
    # opset 11 Resize (linear, half_pixel) by applying the same linear
    # interpolation weights horizontally and then vertically.
    src, dst = node.input[0], node.output[0]
    n, m = sizes[src], sizes[dst]
    linear = np.zeros((n, m), dtype=np.float32)
    for j in range(m):
        x = max(0, min(n - 1, (j + 0.5) * n / m - 0.5))
        i = int(x)
        linear[i, j] = 1 - (x - i)
        if i + 1 < n:
            linear[i + 1, j] = x - i
    key = f"linear_{n}_{m}"
    weights[key] = numpy_helper.from_array(linear, key)
    weights[key + "_T"] = numpy_helper.from_array(linear.T, key + "_T")
    nodes.append(helper.make_node("MatMul", [src, key], [dst + "_row"]))
    nodes.append(helper.make_node("MatMul", [key + "_T", dst + "_row"], [dst]))
used = {name for node in nodes for name in node.input}
graph.ClearField("node")
graph.node.extend(nodes)
graph.ClearField("initializer")
graph.initializer.extend(tensor for name, tensor in weights.items() if name in used)
model.ir_version = 4
model.opset_import[0].version = 9
onnx.checker.check_model(model, full_check=True)
result = model.SerializeToString()

reference, adapted = (ort.InferenceSession(data, providers=["CPUExecutionProvider"]) for data in [source, result])
for seed in range(8):
    data = {"x": np.random.default_rng(seed).uniform(-1, 1, (1, 3, 192, 192)).astype(np.float32)}
    expected = reference.run(None, data)[0]
    actual = adapted.run(None, data)[0]
    np.testing.assert_allclose(actual, expected, atol=2e-5, rtol=0)
target = Path(__file__).resolve().parents[2] / "Mpv/Models/pphumanseg.onnx"
target.write_bytes(result)
print(target.name, hashlib.sha256(result).hexdigest())
