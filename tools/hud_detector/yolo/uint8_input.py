"""Give an exported YOLO ONNX model a uint8 input, scaling to 0..1 inside the graph.

The Ultralytics export takes float32 NCHW RGB in 0..1. This adds Cast(uint8 -> float) and Mul(1/255) in front of
the first layer and leaves every weight alone, so the network computes exactly what it did on float input packed
with the same float32 1/255 the agent uses. The input keeps its name and dimension names ("batch", "height",
"width"), which the agent overrides by name. Feeding uint8 cuts the input tensor, and the agent's copy to the GPU,
to a quarter of the size.

    python tools/hud_detector/yolo/uint8_input.py model.onnx                  # converts in place
    python tools/hud_detector/yolo/uint8_input.py model.onnx -o out.onnx
"""
from __future__ import annotations

import argparse
from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper

SCALE_KEY = "input_scale"


def is_uint8_input(model: onnx.ModelProto) -> bool:
    return model.graph.input[0].type.tensor_type.elem_type == TensorProto.UINT8


def convert(model: onnx.ModelProto) -> onnx.ModelProto:
    """Returns the model with a uint8 first input. A model that already takes uint8 is returned unchanged."""
    if is_uint8_input(model):
        return model
    graph = model.graph
    image = graph.input[0]
    if image.type.tensor_type.elem_type != TensorProto.FLOAT:
        raise ValueError(f"expected a float32 input, found element type {image.type.tensor_type.elem_type}")
    name = image.name
    as_float, scaled, scale = f"{name}_float", f"{name}_scaled", f"{name}_scale"
    taken = {n for node in graph.node for n in (*node.input, *node.output)} | {i.name for i in graph.initializer}
    if taken & {as_float, scaled, scale}:
        raise ValueError("the model already uses the names this conversion adds")

    for node in graph.node:
        for i, value in enumerate(node.input):
            if value == name:
                node.input[i] = scaled
    for output in graph.output:
        if output.name == name:
            raise ValueError("the model outputs its own input")

    # float32(1) / float32(255) is the agent's 1.0f / 255.0f, so Mul reproduces its packing bit for bit.
    graph.initializer.append(numpy_helper.from_array(np.float32(1.0) / np.float32(255.0), scale))
    prefix = [
        helper.make_node("Cast", [name], [as_float], name=f"{name}/to_float", to=TensorProto.FLOAT),
        helper.make_node("Mul", [as_float, scale], [scaled], name=f"{name}/scale"),
    ]
    nodes = prefix + list(graph.node)
    del graph.node[:]
    graph.node.extend(nodes)
    image.type.tensor_type.elem_type = TensorProto.UINT8

    props = {p.key: p for p in model.metadata_props}
    entry = props.get(SCALE_KEY) or model.metadata_props.add()
    entry.key, entry.value = SCALE_KEY, "uint8 input, scaled by 1/255 in the graph"
    onnx.checker.check_model(model)
    return model


def convert_file(source: Path, target: Path | None = None) -> Path:
    target = target or source
    model = onnx.load(str(source))
    already = is_uint8_input(model)
    onnx.save(convert(model), str(target))
    print(f"{'Already uint8' if already else 'Converted to uint8 input'}: {target} ({target.stat().st_size:,} bytes)", flush=True)
    return target


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("model", type=Path)
    parser.add_argument("-o", "--output", type=Path, help="Output path (default: replace the input file)")
    args = parser.parse_args()
    convert_file(args.model, args.output)


if __name__ == "__main__":
    main()
