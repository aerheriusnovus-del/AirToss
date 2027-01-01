"""Offline model of a sender-side delay transition, no hardware or IPC changes."""
import math

RATE = 44_100
SLEW = 0.005


def simulate(initial_ms, target_ms):
    initial = initial_ms * RATE / 1000
    target = target_ms * RATE / 1000
    delay = initial
    previous_source = -initial - 1
    max_step = 0.0
    for output_frame in range(RATE * 20):
        remaining = target - delay
        delay += max(-SLEW, min(SLEW, remaining))
        source = output_frame - delay
        step = source - previous_source
        assert source <= output_frame, "reading audio that has not arrived"
        assert 0 < step <= 1 + SLEW + 1e-8, "discontinuous timeline"
        max_step = max(max_step, abs(step - 1))
        previous_source = source
        if abs(delay - target) < 1e-7:
            return (output_frame + 1) / RATE, delay / RATE * 1000, max_step
    raise AssertionError("transition did not complete")


if __name__ == '__main__':
    for start, end in ((60, 120), (120, 60)):
        duration, reached, max_step = simulate(start, end)
        assert math.isclose(reached, end, abs_tol=1e-6)
        assert 11.9 < duration < 12.1
        print(f'{start} -> {end} ms: {duration:.3f} s, max speed deviation {max_step:.3%}')
    print('PASS: simulated sender delay only; no HomePod or audio quality verification')
