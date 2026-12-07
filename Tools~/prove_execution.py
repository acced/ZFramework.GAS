"""SMT obligations for the single-threaded execution model (pip install z3-solver==4.13.3.0).

These are proofs of the transitions below, not symbolic execution of C# or Unity.
ExecutionProperties and CastInputPropertyTests test the correspondence on actual runtimes.
"""
from z3 import And, Array, Bool, If, Implies, Int, Ints, IntSort, Not, Or, Select, Solver, Store, sat, unsat


def prove(name, assumptions, claim):
    s = Solver()
    s.add(*assumptions, Not(claim))
    result = s.check()
    if result != unsat:
        raise AssertionError((name, result, s.model() if result == sat else s.reason_unknown()))
    print("UNSAT", name)


def slots():
    # A slot holds zero or a unique registration ID (a run, not just a task reference).
    a, entry = (Array(s, IntSort(), IntSort()) for s in ("slots", "entry"))
    n, boundary, i, j, old, run = Ints("n boundary i j old run")
    prefix = [0 <= i, i < boundary, boundary <= n]
    unchanged_or_removed = lambda x: Or(Select(x, i) == 0, Select(x, i) == Select(entry, i))
    hypotheses = prefix + [unchanged_or_removed(a)]
    prove("frame invariant initially", prefix, unchanged_or_removed(entry))
    prove("cancel preserves frame membership", hypotheses, unchanged_or_removed(Store(a, j, 0)))
    prove("append preserves frame membership", hypotheses, unchanged_or_removed(Store(a, n, run)))
    restart = Store(Store(a, old, 0), n, run)
    prove("restart never republishes in the frame prefix", hypotheses + [0 <= old, old < n, run != 0],
          And(unchanged_or_removed(restart), Select(restart, old) == 0, Select(restart, n) == run))
    # A strict descending cursor visits every still-live original slot at most once;
    # no callback changes it, n may only grow until the outermost traversal exits.
    cursor, later, steps = Ints("cursor later steps")
    prove("no repeated slot after one or more iterations", [steps > 0, later == cursor - steps], later < cursor)

    # Compact loop invariant: [0, write) is the original live prefix in order, [read, n) is unread.
    read, write, rank, v = Ints("read write rank v")
    w = If(v == 0, write, write + 1)
    b = If(v == 0, a, Store(a, write, v))
    hyp = [0 <= write, write <= read, read < n, Select(a, read) == v]
    prove("compaction preserves old ranks and unread suffix", hyp,
          And(w <= read + 1, Implies(And(0 <= rank, rank < write), Select(b, rank) == Select(a, rank)),
              Implies(And(read < rank, rank < n), Select(b, rank) == Select(a, rank)),
              Implies(v != 0, Select(b, write) == v)))
    # Witness of the old algorithm when OnEnd starts the same object before Remove runs.
    s = Solver()
    obj = Int("task_object")
    bad = Store(Store(a, 0, obj), 1, obj)
    s.add(obj > 0, Select(bad, 0) == Select(bad, 1))
    if s.check() != sat:
        raise AssertionError("missing old-registration witness")
    print("SAT old restart: slots 0 and 1 both reference task", s.model()[obj])


def payments():
    # One manual commit step; no user callbacks, side effects from magnitude evaluation, or refunds.
    balance, cost, charges, version, request = Ints("balance cost charges version request")
    active, paid, gate = (Bool(x) for x in ("active", "paid", "gate"))
    debit = And(active, request == version, gate, Not(paid), balance >= cost)
    next_paid = Or(paid, debit)
    next_charges = charges + If(debit, 1, 0)
    next_balance = balance - If(debit, cost, 0)
    hyp = [cost >= 0, charges == If(paid, 1, 0)]
    prove("at most one debit per activation; induction from unpaid", hyp,
          And(next_charges == If(next_paid, 1, 0), next_charges <= 1))
    prove("stale or denied command cannot charge", hyp + [Or(request != version, Not(gate), Not(active))],
          And(next_balance == balance, next_paid == paid))
    prove("repeating a paid commit preserves balance", hyp + [paid], next_balance == balance)


if __name__ == "__main__":
    slots()
    payments()
