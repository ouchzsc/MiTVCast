"""Render the original 1.9.8 effect for comparison without replacing the selected production audio."""
from math import sin, exp, tanh, tau
from pathlib import Path
import struct
import wave

rate = 24000
duration = 2.2
hit = .75
seed = 217303
bands = [0.] * 6
weights = [1 - exp(-tau * f / rate) for f in (56, 142, 335, 790, 1910, 5300)]
samples = []


def sweep(t, end, drop, decay):
    return tau * (end * t + drop * decay * (1 - exp(-t / decay)))


for i in range(round(rate * duration)):
    t = i / rate
    seed = (1664525 * seed + 1013904223) & 0xffffffff
    white = seed / 2147483648. - 1
    for k, a in enumerate(weights):
        bands[k] += a * (white - bands[k])
    low, bass, mid, body, air, top = bands
    # Air over each fold of the mark, converging on one downstroke.
    u = min(1., t / hit)
    lift = exp(-max(0., t-hit)*10.)
    x = (1.04 * (mid-low) + .23 * (air-body)) * u**2 * lift
    x += .129 * u**1.55 * sin(tau * (36*t + 27*t*t)) * lift
    for peak in (.14, .34, .54, .72):
        x += .09 * (air-mid) * exp(-((t-peak)/.052)**2)
    d = t - hit
    if d >= 0:
        p = sweep(d, 49, 92, .039)
        pressure = .84 * sin(p) + .29 * sin(p*2.02) + .14 * sin(p*3.07)
        impulse = pressure * exp(-3.04*d) + .51 * sin(sweep(d, 121, 189, .017)) * exp(-16*d)
        impulse += (1.8 * (body-low) + .7 * (top-body)) * exp(-43*d)
        impulse += 1.07 * (mid-low) * exp(-4.9*d)
        # A short metallic reflection and a diffuse, airy tail.
        for f, decay in ((286, 7), (621, 6), (967, 5), (1703, 6), (3174, 9)):
            impulse += .053 * sin(tau * f * d) * exp(-decay*d)
        impulse += (.105 * (top-body) + .27 * (air-bass)) * exp(-3.2*d)
        x += impulse * (1-exp(-1100*d))
    tail = 0.
    for delay, gain in ((971, .12), (1433, -.096), (2903, .083), (5117, -.055)):
        if i >= delay:
            tail += gain * samples[i-delay]
    samples.append(.63 * tanh(1.36*x + tail) * min(1., t/.045, (duration-t)/.25))

path = Path(__file__).resolve().parents[1] / '.build' / 'legacy-startup' / 'mitv_start.wav'
path.parent.mkdir(exist_ok=True, parents=True)
with wave.open(str(path), 'wb') as w:
    w.setparams((1, 2, rate, 0, 'NONE', 'not compressed'))
    w.writeframes(struct.pack('<%dh' % len(samples), *(round(v * 32767) for v in samples)))
