"""Rebuild the bundled FSRCNN ONNX model. See SuperResolution/README.md."""
from pathlib import Path
import hashlib
import urllib.request

import numpy as np
import torch
import torch.nn.functional as F
from tensorboard.compat.proto.graph_pb2 import GraphDef

dest = Path(__file__).resolve().parents[1] / 'src/NovaVMS.App/SuperResolution'
dest.mkdir(exist_ok=True)
torch.set_num_threads(4)


def fetch(name, url, sha):
    path = Path(name)
    if not path.exists():
        urllib.request.urlretrieve(url, path)
    if hashlib.sha256(path.read_bytes()).hexdigest() != sha:
        raise ValueError(f'Unexpected checksum for {name}')
    return path


class FSRCNN(torch.nn.Module):
    def __init__(self):
        super().__init__()
        path = fetch('fs.pb', 'https://raw.githubusercontent.com/Saafke/FSRCNN_Tensorflow/master/models/FSRCNN_x2.pb',
                     '366b33f0084c7b3f2bf6724f0a2c77bca94fcec9d7b6d72389d330073b380d5c')
        self.weights = {}
        for node in GraphDef.FromString(path.read_bytes()).node:
            if node.op == 'Const' and node.name.startswith(('alpha', 'b', 'f')):
                t = node.attr['value'].tensor
                values = np.frombuffer(t.tensor_content, np.float32).copy() if t.tensor_content else list(t.float_val)
                self.weights[node.name] = torch.tensor(values).reshape([d.size for d in t.tensor_shape.dim])

    def forward(self, rgb):
        y = (rgb * torch.tensor([.299, .587, .114]).view(1, 3, 1, 1)).sum(1, keepdim=True)
        x = y
        w = self.weights
        for i in range(1, 9):
            kernel = w[f'f{i}'].permute(3, 2, 0, 1)
            x = F.conv2d(x, kernel, padding=kernel.shape[-1] // 2)
            if i < 8:
                x = F.prelu(x + w[f'b{i}'].view(1, -1, 1, 1), w[f'alpha{i}'])
        return F.pixel_shuffle(x, 2) + w['b8'] + F.interpolate(rgb - y, scale_factor=2, mode='bilinear', align_corners=False)


if __name__ == '__main__':
    import onnxruntime as ort
    model = FSRCNN()
    filename = dest / 'FSRCNN.onnx'
    data = torch.rand(1, 3, 64, 96)
    torch.onnx.export(model.eval(), data, filename, opset_version=17, dynamo=False,
                      input_names=['frames'], output_names=['image'],
                      dynamic_axes={'frames': {2: 'height', 3: 'width'}, 'image': {2: 'out_h', 3: 'out_w'}})
    session = ort.InferenceSession(str(filename), providers=['CPUExecutionProvider'])
    data = torch.rand(data.shape[0], 3, 96, 128)
    result = session.run(None, {'frames': data.numpy()})[0]
    error = np.abs(result - model(data).numpy())
    print(filename.name, result.shape, 'mean error', error.mean(), 'max error', error.max(), flush=True)
    assert error.mean() < 1e-4
