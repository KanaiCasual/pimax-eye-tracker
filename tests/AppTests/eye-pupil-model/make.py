# Makes model.onnx here: a tiny eye model with the contract's v3.1 outputs (the 7 of v3, then "pupil" [n,3]), whose answers depend
# only on the eye id channel, so a test knows them: left pupil (0.30, 0.40), logit 2; right, as the network sees it (mirrored),
# (0.70, 0.50), logit -2. Run with the training toolchain's Python (onnx): python make.py
import os
import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper

def head(name, w, b):
    # features [m0, eye_id] -> [n, k]: Gemm(features, W [2, k]) + b
    return [numpy_helper.from_array(np.array(w, np.float32), name + "_w"), numpy_helper.from_array(np.array(b, np.float32), name + "_b")], \
           helper.make_node("Gemm", ["feat", name + "_w", name + "_b"], [name])

heads = {
    "gaze": ([[0, 0], [0.2, 0]], [0.1, -0.05]),
    "gaze_logvar": ([[0, 0], [0, 0]], [-3, -3]),
    "openness": ([[0], [0]], [0.9]),
    "squint": ([[0], [0]], [0.1]),
    "wide": ([[0], [0]], [0.05]),
    "brow_up": ([[0], [0]], [0.0]),
    "brow_down": ([[0], [0]], [0.0]),
    "pupil": ([[0, 0, 0], [0.4, 0.1, -4.0]], [0.30, 0.40, 2.0]),
}
inits, nodes, outs = [], [helper.make_node("GlobalAveragePool", ["input"], ["pooled"]), helper.make_node("Flatten", ["pooled"], ["feat"], axis=1)], []
for name, (w, b) in heads.items():
    i, n = head(name, w, b)
    inits += i; nodes.append(n)
    outs.append(helper.make_tensor_value_info(name, TensorProto.FLOAT, ["n", len(b)]))
graph = helper.make_graph(nodes, "daeye_eye_pupil_tiny", [helper.make_tensor_value_info("input", TensorProto.FLOAT, ["n", 2, 112, 112])], outs, inits)
model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 17)], producer_name="daeye AppTests")
model.ir_version = 8
onnx.checker.check_model(model)
onnx.save(model, os.path.join(os.path.dirname(os.path.abspath(__file__)), "model.onnx"))
