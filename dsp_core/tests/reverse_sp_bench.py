"""Reverse SP validation. Run with Python x64, NumPy, SciPy and a Release DspCore.dll."""
import ctypes as C
import argparse
from pathlib import Path
import numpy as np
from scipy.signal import hilbert, fftconvolve

BASE = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('library', type=Path, nargs='?', default=BASE/'out/build/x64-Release/DspCore.dll')
parser.add_argument('--validation', action='store_true', help='Change the template, offsets, drift and generated noise')
parser.add_argument('--holdout', action='store_true', help='Third template and new noise seed for final check')
args = parser.parse_args()
dll = C.CDLL(str(args.library.resolve()))
I,D,P = C.c_int32,C.c_double,C.c_void_p
T = 20152.32
H = T / 17056

class Config(C.Structure):
    _fields_ = [('source',I),('path',C.c_char*260),('bits',I),('gain',I),
                ('carrier',D),('fs',D),('corrector',I),('fmt',I),('code',I),
                ('ig',I),('threshold',I),('track',I),('speed',I),('fir',C.c_char*260),
                ('ref',D*5),('nubt',I)]

class Grid(C.Structure):
    _fields_ = [('sp',D),('step',D),('phase',D),('period',D),('codes',C.c_uint8*256),
                ('prior',I),('number',I),('positions',D*128),('pct',I),('drift',I)]

class Block(C.Structure):
    _fields_ = [('cfg',Config),('segment',C.c_int64),('first',C.c_int64),
                ('delay',D),('count',I),('grids',C.POINTER(Grid)),
                ('has_clock',C.c_uint32),('batch_index',C.c_uint32),
                ('batch_ms',C.c_uint32),('batch_offset',C.c_uint32)]

class Signal(C.Structure):
    _fields_ = [('raw',P),('filtered',C.POINTER(D)),('n',I),('flags',I)]

assert C.sizeof(Config)==624 and C.sizeof(Grid)==1328
cfg = Config()
dll.dsp_config_default(C.byref(cfg))
cfg.fs,cfg.carrier,cfg.fmt,cfg.code,cfg.threshold,cfg.corrector,cfg.track = 500,16,13,0,55,1,1
dll.dsp_create.restype = P
dll.dsp_history_block_v1.restype = C.POINTER(Block)
prev = dll.dsp_history_previous_v1
prev.argtypes = [P,P,I,P,C.c_int64,P,I]

def replay(name,x=None):
    if x is None:
        x = np.fromfile(BASE/'tests/fixtures'/('ads1282_500hz_'+name+'.i32'),'<i4').astype(float)
    parts,grids = [],[]
    @C.CFUNCTYPE(None,C.POINTER(Signal),P)
    def collect(s,_):
        b = dll.dsp_history_block_v1().contents
        parts.append(np.ctypeslib.as_array(s.contents.filtered, (s.contents.n,)).copy())
        for i in range(b.count):
            grids.append(Grid.from_buffer_copy(b.grids[i]))
    callbacks = (P*5)(None,None,None,C.cast(collect,P),None)
    eng = P(dll.dsp_create(C.byref(cfg),callbacks))
    assert eng and dll.dsp_set_pc_filter_mode(eng,1)==0
    try:
        for i in range(0,len(x),250):
            a = x[i:i+250]
            assert dll.dsp_push_samples(eng,P(a.ctypes.data),len(a),0)==0
    finally:
        dll.dsp_destroy(eng)
    y = np.concatenate(parts)
    assert len(y)==len(x)
    print(name,len(y),'live grids (sp,phase,prior,pct)',[(round(g.sp,2),round(g.phase,3),g.prior,g.pct) for g in grids])
    return y,grids

def trace(x,sp,phase,period=T):
    assert x.dtype==float and x.flags.c_contiguous
    g = Grid(sp,period/17056,phase,period)
    profile = (D*13)()
    hits = []
    while g.sp >= T-35:
        for k in (1,2):
            r = prev(C.byref(cfg),C.byref(g),k,profile,0,x.ctypes.data,len(x))
            if r==0:
                if k==2: hits.append((g.sp+g.period,0))
                hits.append((g.sp,g.pct))
                break
            assert r==-5
        else: break
    return hits[::-1]

# Reference uses full-record IQ envelope stacking without the reverse gates.
bits = np.repeat([1. if i=='1' else -1. for i in bin(0xa5995a55955aaa666969a9a6596a5669)[2:]],13)
def reference(y):
    z = np.interp(np.arange(0,len(y)-1,H),np.arange(len(y)),y)
    n = len(bits)
    def sums(x):
        a = np.r_[0,np.cumsum(x)]
        return a[n:]-a[:-n]
    iq = fftconvolve(z,hilbert(bits)[::-1].conj(),'valid')/np.sqrt(n*np.maximum(1e-12,sums(z*z)-sums(z)**2/n))
    period = 17056
    candidates = np.arange(period)
    scores = np.array([np.abs(iq[j::period]).mean() for j in candidates])
    j = int(scores.argmax())
    peaks = []
    for pos in range(j,len(iq),period):
        l = max(0,pos-10)
        m = l+abs(iq[l:pos+11]).argmax()
        peaks.append((m*H,np.angle(iq[m]),abs(iq[m])))
    return peaks

if __name__=='__main__':
    noise,nplans = replay('noise')
    weak,plans = replay('f13_16hz_lowpwr')
    strong,_ = replay('f13_16hz')
    for y in (weak,strong):
        peaks = reference(y)
        print('IQ reference',np.round(peaks,3))
        print('forced last anchor',trace(y,*peaks[-1][:2]))
    # Four complete frames; the fifth preamble occurs before the recording ends.
    observed = [g.sp for g in plans if not g.prior]
    for g in plans:
        if g.prior:
            recovered = trace(weak,g.sp+g.period*g.prior,g.phase,g.period)
            print('actual lock',recovered)
            observed.extend(pos for pos,_ in recovered)
    expected = [pos for pos,_,_ in reference(weak) if pos+T<=len(weak)]
    assert len(expected)==4 and len(observed)==4 and not nplans
    assert np.max(np.abs(np.array(expected)-sorted(observed))) <= 8

    # A controlled, correctly phased last SP after actual noise. Interleaved
    # search positions let us see narrow false-acceptance regions, not IID trials.
    index, ph = (33885, -2.958) if args.validation else (74191, -2.953)
    if args.holdout: index, ph = 13732, -2.936
    template = strong[index:index+1966].copy()
    template -= template.mean()
    template /= template.std()
    offset = 37 if args.holdout else 23 if args.validation else 0
    def negatives(data, stride, offset):
        counts = np.zeros(5,int)
        examples = []
        for i in range(600+offset,len(data)-20200-2000,stride):
            right = round(i+T)
            x = data[:right+1966].copy()
            sign = 1 if i%2 else -1
            x[right:] = sign*template*data.std()
            hits = trace(x,right,ph+(0 if sign==1 else np.pi))
            counts += [1,bool(hits),len(hits),sum(v>0 for _,v in hits),sum(v==0 for _,v in hits)]
            if hits: examples.append((i,hits))
        print('anchor trials, false chains, false frames, observed, predicted',counts,examples[:3])
    negatives(noise,53,offset)
    white,_ = replay('white',np.random.default_rng(60493 if args.holdout else 20261214 if args.validation else 1282).normal(size=len(noise)))
    negatives(white,53,offset)
    # Three known SPs + a strong anchor. Each SP has individually set RMS
    # relative to the filtered noise at its location. No other vectors added.
    for data in (noise,white):
        print('real noise' if data is noise else 'synthetic white')
        for db in [-3,-6,-9,-12]:
            tally = np.zeros(6,int)
            for i in range(96):
                starts = [500+271*i+offset*5]
                for j in range(3):
                    starts.append(starts[-1]+20152+round(12*np.sin(i+j+offset)))
                x = data.copy()
                for j,start in enumerate(starts):
                    win = x[start:start+1966]
                    win += template*win.std()*(3 if j==3 else 10**(db/20))
                hits = trace(x,starts[-1],ph)
                matched = set()
                pred = 0
                for pos,pct in hits:
                    ix = np.argmin(abs(np.array(starts[:-1])-pos))
                    if abs(starts[ix]-pos)<=8 and ix not in matched:
                        matched.add(ix)
                        pred += pct==0
                if len(hits)>len(matched): print('unmatched',db,starts,hits)
                tally += [3,len(matched),3-len(matched),len(hits)-len(matched),pred,len(matched)==3]
            print(db,'dB total/matched/missed/extra/predicted/complete chains',tally)

