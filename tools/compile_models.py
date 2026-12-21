#!/usr/bin/env python3
"""Compile the three pinned TFL3 graphs to XNNPACK plans. No tensor weights in the output."""
import sys
import zlib
from package import MODELS, PINS, checked
import hashlib, struct, math
from pathlib import Path

class Table:
    """Read one FlatBuffers table in the three hash-checked TFL3 models."""
    def __init__(self, data, pos):
        self.data = data
        self.pos = pos
        self.vt = pos - self.read('i', pos)

    def read(self, kind, pos):
        return struct.unpack_from('<' + kind, self.data, pos)[0]

    def field(self, n):
        offset = 4 + n * 2
        if offset < self.read('H', self.vt):
            delta = self.read('H', self.vt + offset)
            if delta:
                return self.pos + delta
        return 0

    def val(self, n, fmt='i', default=0):
        p = self.field(n)
        return self.read(fmt, p) if p else default

    def ptr(self, n):
        p = self.field(n)
        return p + self.read('I', p) if p else 0

    def child(self, n):
        p = self.ptr(n)
        return Table(self.data, p) if p else None

    def vector(self, n):
        p = self.ptr(n)
        return (p+4, self.read('I', p)) if p else (0, 0)

    def tables(self, n):
        p, size = self.vector(n)
        return [Table(self.data, i + self.read('I', i)) for i in range(p, p+4*size, 4)]

    def ints(self, n):
        p, size = self.vector(n)
        return struct.unpack_from('<%di' % size, self.data, p)

def read_model(data):
    model = Table(data, struct.unpack_from('<I', data)[0])
    graph, = model.tables(2)
    codes = [max(code.val(0,'b'), code.val(3)) for code in model.tables(1)]
    buffers = [t.vector(0) for t in model.tables(4)]
    tensors = [(t.ints(0), t.val(1,'b'), *buffers[t.val(2)]) for t in graph.tables(0)]
    ops = [(codes[op.val(0)], op.ints(1), op.ints(2)[0], op.child(4)) for op in graph.tables(3)]
    return tensors, ops, graph.ints(1), graph.ints(2)

def compile_plan(path, key):
    data = checked(path, PINS[path.name][0]).read_bytes()
    if data[4:8] != b'TFL3':
        raise ValueError(path.name)
    tensors, ops, ins, outs = read_model(data)
    external = ins + outs
    constants = {}
    nodes = []

    def ints(i):
        _, kind, pos, size = tensors[i]
        if kind != 2 or not size:
            raise ValueError('Expected a static int32 tensor')
        return struct.unpack_from('<%di' % (size // 4), data, pos)

    def shape(i):
        return tensors[i][0]

    def emit(name, args, dest, *params):
        if len(args) > 3 or len(params) > 8 or any(i < 0 for i in args):
            raise ValueError((name, args, params))
        inputs = ','.join(map(str, args))
        opts = ','.join(map(str, params))
        nodes.append('    {Op::%s, {%s}, %d, {%s}},' % (name, inputs, dest, opts))

    def check(condition):
        if not condition:
            raise ValueError('Unexpected operator parameters in ' + path.name)

    for code, args, out, o in ops:
        a = args[0]
        if code == 6:  # Resolve constant float16 -> float32 during model initialization.
            check(tensors[a][1] == 1 and shape(a) == shape(out))
            constants[out] = tensors[a]
        elif code in (3, 4):
            dw = int(code == 4)
            check(not dw or o.val(3) == 1)
            act = o.val(3 + dw, 'b')
            check(act in (0, 1) and o.val(0, 'b') in (0, 1))
            emit('Depthwise' if dw else 'Conv', args, out,
                 o.val(2), o.val(1), o.val(5+dw, 'i', 1), o.val(4+dw, 'i', 1),
                 act, int(o.val(0,'b') == 0))
        elif code == 17:
            check(o.val(5,'b') == 0)
            emit('MaxPool', args, out, o.val(4), o.val(3), o.val(2), o.val(1),
                 int(o.val(0,'b') == 0))
        elif code == 67:
            check(ints(a) == shape(out) and o.val(3,'b') == 0 and o.val(0,'b') == 0)
            check(shape(args[1])[1:3] == (o.val(2), o.val(1)) == (2, 2))
            emit('Deconv', [args[2], args[1], args[3]], out)
        elif code in (0, 18):
            check(not o or o.val(0,'b') == 0)
            emit('Add' if code == 0 else 'Multiply', args, out)
        elif code == 34:
            pads = ints(args[1])
            check(len(pads) == 8 and min(pads) >= 0)
            emit('Pad', [a], out, *pads[::2], *pads[1::2])
        elif code == 19:
            emit('Relu', args, out)
        elif code == 54:
            emit('Prelu', args, out)
        elif code == 22:
            check(math.prod(shape(a)) == math.prod(shape(out)))
            emit('Reshape', [a], out)
        elif code == 39:
            check(len(ints(args[1])) == 4)
            emit('Transpose', [a], out, *ints(args[1]))
        elif code == 25:
            check(o.val(0, 'f') == 1.0)
            emit('Softmax', [a], out)
        elif code == 74:
            check(ints(args[1]) == (2,) and o.val(0,'b') and shape(a)[2] in (16, 64))
            emit('Sum', [a], out)
        elif code == 23:
            check(not o.val(2,'b') and o.val(3,'b'))
            emit('Bilinear', [a], out)
        elif code == 97:
            b, h, w, c = shape(a)
            check(not o.val(0,'b') and o.val(1,'b') and b == 1 and shape(out) == (1,2*h,2*w,c))
            emit('Nearest2x', [a], out)
        elif code == 2:
            check(len(args) == 2 and not o.val(1,'b'))
            emit('Concat', args, out, o.val(0))
        else:
            raise ValueError('Unsupported TFLite operator %d' % code)

    values = []
    for i, tensor in enumerate(tensors):
        dims, dtype, offset, size = constants.get(i, tensor)
        if tensor[1] != 0:  # Raw FP16 sources and int32 operator attributes.
            continue
        check(1 <= len(dims) <= 4 and min(dims) > 0)
        check(not size or (math.prod(dims) * (2 if dtype == 1 else 4) == size and offset + size <= len(data)))
        slot = external.index(i) if i in external else -1
        values.append('    {%d, %d, %d, %d, %d, {%s}},' %
                      (i, slot, offset, dtype, len(dims), ','.join(map(str, dims))))
    return '\n'.join(['static constexpr Tensor ' + key + 'Values[] = {', *values, '};',
                      'static constexpr Node ' + key + 'Nodes[] = {', *nodes, '};',
                      'static constexpr Plan ' + key + ' = {%d, 0x%08xu, %d, %d, %sValues, %sNodes};' %
                      (len(data), zlib.crc32(data), len(tensors), len(external), key, key)])

if __name__ == '__main__':
    cache, output = map(Path, sys.argv[1:])
    plans = [compile_plan(cache / name, key)
             for name, key in zip(MODELS[:3], ('detectorPlan','meshPlan','segmentPlan'))]
    output.write_bytes(('\n'.join(plans)+'\n').encode())
