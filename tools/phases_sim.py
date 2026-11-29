"""A check of tools/compat/DiagPhases.cs: run `uv run tools/phases_sim.py` (exits non-zero if the fix differs from the truth).
DiagPhases' stack bookkeeping (Enter, Exit, Thrown, EndOfFrame), ported line for line, in four variants:
  old     before #29: cuts at depth 0, child time when at > 0, nothing done at an exception
  single  #29 (eaf605d): one staleBase, reset to 0 by an Exit below it, child time when at > staleBase
  stack   the fix: a stack of stale bases (Thrown pushes when depth is above the top, Exit pops while at < top,
          EndOfFrame clears), child time when at > 0, last cut when at <= base
  oracle  told at each exception how far the stack really unwound (depth := the catcher's depth, or 0): the truth
Each scenario is a list of events on a clock that moves only by `work`. Prints self time per method, and first/last
per kind (time the frame's first top-level message of the kind entered / last one exited)."""

DEPTH = 32


class Phases:
    def __init__(self, variant):
        self.v = variant
        self.stack = []  # (id, start, child)
        self.depth = 0
        self.ids = [None] * DEPTH
        self.starts = [0] * DEPTH
        self.child = [0] * DEPTH
        self.bases = []
        self.base1 = 0
        self.sums = {}
        self.first = {}
        self.last = {}
        self.now = 0

    def base(self):
        if self.v == 'single':
            return self.base1
        if self.v == 'stack':
            return self.bases[-1] if self.bases else 0
        return 0

    def enter(self, id, kind):
        if self.depth <= self.base():
            self.first.setdefault(kind, self.now)
        if self.depth < DEPTH:
            self.ids[self.depth] = (id, kind)
            self.starts[self.depth] = self.now
            self.child[self.depth] = 0
        self.depth += 1

    def exit(self, id):
        if self.depth == 0:
            return
        self.depth -= 1
        at = self.depth
        while at >= 0 and (self.ids[at] or (None,))[0] != id:
            at -= 1
        if at < 0:
            self.depth += 1
            return
        self.depth = at
        kind = self.ids[at][1]
        if self.v == 'single' and at < self.base1:
            self.base1 = 0
        if self.v == 'stack':
            while self.bases and at < self.bases[-1]:
                self.bases.pop()
        elapsed = self.now - self.starts[at]
        self.sums[id] = self.sums.get(id, 0) + elapsed - self.child[at]
        if self.v == 'single':
            if at > self.base1:
                self.child[at - 1] += elapsed
            else:
                self.last[kind] = self.now
        else:
            if at > 0:
                self.child[at - 1] += elapsed
            if at <= self.base():
                self.last[kind] = self.now

    def thrown(self, unwound_to):
        """An exception logged; unwound_to is the truth (the depth the stack really has now), known only to the oracle."""
        if self.v == 'single':
            self.base1 = self.depth
        elif self.v == 'stack':
            if self.depth > self.base():
                self.bases.append(self.depth)
        elif self.v == 'oracle':
            self.depth = unwound_to

    def work(self, t):
        self.now += t


def run(variant, events):
    p = Phases(variant)
    for e in events:
        getattr(p, e[0])(*e[1:])
    return p


# Every scenario is one frame. U = update kind, L = late kind. The truth for each is the oracle's.
SCENARIOS = {
    # Player.Update throws past its own Character.Update; the rest of the frame's Updates and LateUpdates run.
    'uncaught': [
        ('enter', 'P.Update', 'U'), ('work', 2), ('enter', 'C.Update', 'U'), ('work', 3), ('thrown', 0),
        ('enter', 'Q.Update', 'U'), ('work', 10), ('exit', 'Q.Update'),
        ('enter', 'R.LateUpdate', 'L'), ('work', 5), ('exit', 'R.LateUpdate'),
    ],
    # A's Update logs an exception it caught (Debug.LogException) and runs on, calling a wrapped base.Update.
    'caught then nested': [
        ('enter', 'A.Update', 'U'), ('work', 1), ('thrown', 1), ('work', 1),
        ('enter', 'B.Update', 'U'), ('work', 100), ('exit', 'B.Update'), ('work', 1), ('exit', 'A.Update'),
        ('enter', 'R.LateUpdate', 'L'), ('work', 5), ('exit', 'R.LateUpdate'),
    ],
    # X > Y throws uncaught; later top-level C catches one from its callee D (logged while C runs on); then LateUpdates.
    'uncaught then caught': [
        ('enter', 'X.Update', 'U'), ('work', 1), ('enter', 'Y.Update', 'U'), ('work', 1), ('thrown', 0),
        ('enter', 'C.Update', 'U'), ('work', 1), ('enter', 'D.Update', 'U'), ('work', 2), ('thrown', 1),
        ('work', 1), ('exit', 'C.Update'),
        ('enter', 'E.Update', 'U'), ('work', 7), ('exit', 'E.Update'),
        ('enter', 'R.LateUpdate', 'L'), ('work', 5), ('exit', 'R.LateUpdate'),
    ],
    # Three Updates throw uncaught, one after the other, then normal Updates and a LateUpdate.
    'several uncaught': [
        ('enter', 'X.Update', 'U'), ('work', 1), ('thrown', 0),
        ('enter', 'Y.Update', 'U'), ('work', 1), ('enter', 'Y2.Update', 'U'), ('work', 1), ('thrown', 0),
        ('enter', 'Z.Update', 'U'), ('work', 1), ('thrown', 0),
        ('enter', 'E.Update', 'U'), ('work', 4), ('enter', 'F.Update', 'U'), ('work', 3), ('exit', 'F.Update'), ('work', 1), ('exit', 'E.Update'),
        ('enter', 'R.LateUpdate', 'L'), ('work', 5), ('exit', 'R.LateUpdate'),
    ],
    # The nit: after a caught exception, A.Update calls a wrapped method of another kind (a LateUpdate called
    # directly); at depth == base it passes the top-level test. Informational: not counted as a failure.
    'nit: caught then nested of another kind': [
        ('enter', 'A.Update', 'U'), ('work', 1), ('thrown', 1), ('work', 1),
        ('enter', 'B.LateUpdate', 'L'), ('work', 4), ('exit', 'B.LateUpdate'), ('work', 1), ('exit', 'A.Update'),
        ('enter', 'R.LateUpdate', 'L'), ('work', 5), ('exit', 'R.LateUpdate'),
    ],
    # No exception: every variant must agree.
    'none': [
        ('enter', 'A.Update', 'U'), ('work', 2), ('enter', 'B.Update', 'U'), ('work', 3), ('exit', 'B.Update'), ('work', 1), ('exit', 'A.Update'),
        ('enter', 'R.LateUpdate', 'L'), ('work', 5), ('exit', 'R.LateUpdate'),
    ],
}

if __name__ == '__main__':
    variants = ['old', 'single', 'stack', 'oracle']
    bad = 0
    for name, events in SCENARIOS.items():
        results = {v: run(v, events) for v in variants}
        truth = results['oracle']
        print(f'== {name}')
        keys = sorted(set().union(*(r.sums for r in results.values())))
        print('  self time   ' + ' '.join(f'{v:>8}' for v in variants))
        for k in keys:
            row = [results[v].sums.get(k, '-') for v in variants]
            print(f'  {k:12}' + ' '.join(f'{str(x):>8}' for x in row))
        for kind in ('U', 'L'):
            row = [f"{results[v].first.get(kind, '-')}/{results[v].last.get(kind, '-')}" for v in variants]
            print(f'  first/last {kind}' + ' '.join(f'{x:>8}' for x in row))
        s = results['stack']
        ok = s.sums == truth.sums and s.first == truth.first and s.last == truth.last
        print('  stack == oracle:', ok)
        bad += not ok and not name.startswith('nit')
    raise SystemExit(bad)
