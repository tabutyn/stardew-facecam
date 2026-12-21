"""Developer-only parity check. Uses a local reference C interpreter, never shipped."""
from pathlib import Path
import array
import ctypes as c
import math
import sys

lib = c.CDLL(sys.argv[1])
ptr, uint = c.c_void_p, c.c_size_t

def bind(name, result, *args):
    call = getattr(lib, 'TfLite'+name)
    call.restype, call.argtypes = result, args
    return call

load = bind('ModelCreate', ptr, ptr, uint)
create = bind('InterpreterCreate', ptr, ptr, ptr)
allocate = bind('InterpreterAllocateTensors', c.c_int, ptr)
invoke = bind('InterpreterInvoke', c.c_int, ptr)
get_input = bind('InterpreterGetInputTensor', ptr, ptr, c.c_int)
get_output = bind('InterpreterGetOutputTensor', ptr, ptr, c.c_int)
size = bind('TensorByteSize', uint, ptr)
data = bind('TensorData', ptr, ptr)
dispose = bind('InterpreterDelete', None, ptr)
release = bind('ModelDelete', None, ptr)

with open(sys.argv[3], 'rb') as results:
    for name, side in [('face',128), ('face_landmark',192), ('selfie',256)]:
        buf = (Path(sys.argv[2])/(name+'.tflite')).read_bytes()
        model = load(buf,len(buf))
        net = create(model,None)
        if not net or allocate(net): raise RuntimeError(name)
        peak, rms, checked = 0., 0., 0
        for case in range(3):
            values = array.array('f', (0. if case==0 else (i*73%257-128)/128. if case==1
                                       else (i//(side*3))/side for i in range(side*side*3)))
            x = get_input(net,0)
            if size(x)!=len(values)*4: raise ValueError('Wrong input')
            c.memmove(data(x),values.tobytes(),size(x))
            if invoke(net): raise RuntimeError('Reference invocation failed')
            for index in range(1 if side==256 else 2):
                t = get_output(net,index)
                n = size(t)//4
                actual = array.array('f')
                actual.fromfile(results,n)
                reference = (c.c_float*n).from_address(data(t))
                delta = [abs(a-b) for a,b in zip(actual,reference)]
                if not all(map(math.isfinite,delta)): raise ValueError('Nonfinite output')
                peak = max(peak,max(delta))
                rms = max(rms,math.sqrt(sum(d*d for d in delta)/n))
                checked += n
        print(name,checked,'max absolute error',peak,'worst RMSE',rms,flush=True)
        dispose(net)
        release(model)
        if peak > 0.05 or rms > 0.005: raise ValueError('Excessive numerical deviation')
    if results.read(1): raise ValueError('Unexpected output')
