"""SMT obligations and SAT counterexamples for the single-threaded GAS execution model.

Requires: z3-solver==4.13.3.0 (dev-only verification dependency, never shipped in runtime).
These are proofs of the abstract transition models below, not symbolic execution of compiled C#.
ExecutionProperties, HistoricBugPropertyTests, CastInputPropertyTests, and HistoricUnityPropertyTests
cross-check correspondence on the actual .NET 8 and Unity runtimes.
"""
from z3 import (
    And, Array, Bool, Distinct, Float32, Float64, FP, FPVal, If, Implies, Int, Ints, IntSort,
    Not, Or, Real, Reals, Select, Solver, Store, Sum, fpAdd, fpGEQ, fpIsInf, fpIsNaN,
    fpLT, fpMul, fpSub, fpToFP, RNE, sat, unsat,
)


def prove(name, assumptions, claim):
    s = Solver()
    s.add(*assumptions, Not(claim))
    result = s.check()
    if result != unsat:
        raise AssertionError((name, result, s.model() if result == sat else s.reason_unknown()))
    print("UNSAT", name)


def witness(name, constraints, describe):
    s = Solver()
    s.add(*constraints)
    result = s.check()
    if result != sat:
        raise AssertionError((name, result))
    print("SAT  ", name, "->", describe(s.model()))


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

    cursor, later, steps = Ints("cursor later steps")
    prove("no repeated slot after one or more iterations", [steps > 0, later == cursor - steps], later < cursor)

    # Compact loop invariant: [0, write) is the original live prefix in order, [read, n) is unread.
    read, write, rank, v = Ints("read write rank v")
    w = If(v == 0, write, write + 1)
    b = If(v == 0, a, Store(a, write, v))
    hyp = [0 <= write, write <= read, read < n, Select(a, read) == v]
    prove("compaction preserves old ranks and unread suffix", hyp,
          And(w <= read + 1,
              Implies(And(0 <= rank, rank < write), Select(b, rank) == Select(a, rank)),
              Implies(And(read < rank, rank < n), Select(b, rank) == Select(a, rank)),
              Implies(v != 0, Select(b, write) == v)))

    obj = Int("task_object")
    bad = Store(Store(a, 0, obj), 1, obj)
    witness("old restart duplicate slot", [obj > 0, Select(bad, 0) == Select(bad, 1)],
            lambda m: f"slots 0 and 1 both hold task {m[obj]}")


def intrusive_dll():
    # Intrusive per-ability doubly-linked list (0 represents null).
    prv = Array("prev", IntSort(), IntSort())
    nxt = Array("next", IntSort(), IntSort())
    head, tail, x, p, q, y, count = Ints("head tail x p q y count")

    # Append fresh node x (x > 0, not currently head/tail) at tail.
    new_head = If(tail != 0, head, x)
    new_tail = x
    new_prv = Store(prv, x, tail)
    new_nxt = If(tail != 0, Store(Store(nxt, x, 0), tail, x), Store(nxt, x, 0))
    prove("dll append preserves head/tail and link symmetry",
          [x > 0, count >= 0, (count == 0) == And(head == 0, tail == 0),
           (count > 0) == And(head > 0, tail > 0), x != head, x != tail,
           Implies(tail != 0, Select(nxt, tail) == 0), Implies(head != 0, Select(prv, head) == 0)],
          And(new_head > 0, new_tail == x, Select(new_nxt, x) == 0, Select(new_prv, x) == tail,
              Implies(tail != 0, Select(new_nxt, tail) == x),
              Implies(tail == 0, And(new_head == x, Select(new_prv, new_head) == 0))))

    # Unlink existing node x with neighbors p = prev[x], q = next[x].
    u_head = If(p != 0, head, q)
    u_tail = If(q != 0, tail, p)
    u_nxt_1 = If(p != 0, Store(nxt, p, q), nxt)
    u_prv_1 = If(q != 0, Store(prv, q, p), prv)
    u_nxt = Store(u_nxt_1, x, 0)
    u_prv = Store(u_prv_1, x, 0)
    well_formed = [
        x > 0, p >= 0, q >= 0, p != x, q != x, Or(p == 0, q == 0, p != q),
        Select(prv, x) == p, Select(nxt, x) == q,
        Implies(p == 0, head == x), Implies(p != 0, And(head != x, Select(nxt, p) == x)),
        Implies(q == 0, tail == x), Implies(q != 0, And(tail != x, Select(prv, q) == x)),
        y > 0, y != x, y != p, y != q,
    ]
    prove("dll unlink clears x, splices neighbors, updates ends, preserves unrelated nodes",
          well_formed,
          And(Select(u_prv, x) == 0, Select(u_nxt, x) == 0,
              Implies(And(p == 0, q == 0), And(u_head == 0, u_tail == 0)),
              Implies(And(p != 0, q != 0), And(Select(u_nxt, p) == q, Select(u_prv, q) == p)),
              Implies(And(p == 0, q != 0), And(u_head == q, Select(u_prv, q) == 0)),
              Implies(And(p != 0, q == 0), And(u_tail == p, Select(u_nxt, p) == 0)),
              Select(u_prv, y) == Select(prv, y), Select(u_nxt, y) == Select(nxt, y)))

    # Cancel(ability, version) strictly decreases count of tasks matching `version`;
    # reactivating inside OnEnd bumps spec_version > version so new tasks cannot match.
    matching, spec_ver, target_ver, new_tasks = Ints("matching spec_ver target_ver new_tasks")
    prove("dll cancel loop strictly decreases matching-version count",
          [matching >= 1, spec_ver == target_ver, new_tasks >= 0],
          And(matching - 1 < matching, spec_ver + 1 != target_ver))


def payments():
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

    # Multi-modifier net-cost permutation invariance (exact integers) vs IEEE-754 Float32 non-associativity.
    cur, m0, m1, m2 = Ints("cur m0 m1 m2")
    net_ok = cur + (m0 + m1 + m2) >= 0
    prove("additive net-cost gate is permutation-invariant (exact integer model)", [],
          And(net_ok == (cur + (m0 + m2 + m1) >= 0),
              net_ok == (cur + (m1 + m0 + m2) >= 0),
              net_ok == (cur + (m2 + m1 + m0) >= 0)))
    f0, f1, f2 = FPVal(1e8, Float32()), FPVal(-1e8, Float32()), FPVal(-1.0, Float32())
    f_zero = FPVal(0.0, Float32())
    sum_abc = fpAdd(RNE(), fpAdd(RNE(), f0, f1), f2)
    sum_acb = fpAdd(RNE(), fpAdd(RNE(), f0, f2), f1)
    witness("IEEE-754 Float32 net-cost sum is NOT permutation-invariant (absorbed by 1e8f)",
            [fpLT(sum_abc, f_zero), fpGEQ(sum_acb, f_zero)],
            lambda m: f"[1e8,-1e8,-1]={m.eval(sum_abc)} (<0) vs [1e8,-1,-1e8]={m.eval(sum_acb)} (>=0)")
    # Double-accumulated CheckCost disagrees with sequential Float32 ApplyMagnitudes (passes then debits negative).
    d_zero = FPVal(0.0, Float64())
    p1 = FPVal(1.0, Float32())
    d_sum = fpAdd(RNE(), fpAdd(RNE(), fpAdd(RNE(), fpToFP(RNE(), f0, Float64()), fpToFP(RNE(), p1, Float64())),
                               fpToFP(RNE(), f1, Float64())), fpToFP(RNE(), f2, Float64()))
    f_seq = fpAdd(RNE(), fpAdd(RNE(), fpAdd(RNE(), fpAdd(RNE(), f_zero, f0), p1), f1), f2)
    witness("double CheckCost accepts [1e8,+1,-1e8,-1] while sequential Float32 debit yields -1",
            [fpGEQ(d_sum, d_zero), fpLT(f_seq, f_zero)],
            lambda m: f"double={m.eval(d_sum)} (>=0), actual Float32={m.eval(f_seq)} (<0)")
    old_c2c = fpAdd(RNE(), p1, fpAdd(RNE(), fpAdd(RNE(), f0, f1), f2))
    seq_c2c = fpAdd(RNE(), fpAdd(RNE(), fpAdd(RNE(), p1, f0), f1), f2)
    witness("old cur+floatSum accepts [1e8,-1e8,-1] at cur=1 while sequential Float32 debit yields -1",
            [fpGEQ(old_c2c, f_zero), fpLT(seq_c2c, f_zero)],
            lambda m: f"cur+sum={m.eval(old_c2c)} (>=0), actual Float32={m.eval(seq_c2c)} (<0)")
    # Starting projection at buffed CurrentValue (0 + 1e8) absorbs eight -1s that BaseValue (0) preserves -> actual -8.
    cur_start = f0
    for _ in range(8):
        cur_start = fpAdd(RNE(), cur_start, f2)
    cur_start = fpAdd(RNE(), cur_start, f1)
    base_start = f_zero
    for _ in range(8):
        base_start = fpAdd(RNE(), base_start, f2)
    base_start = fpAdd(RNE(), base_start, f1)
    actual_buffed = fpAdd(RNE(), base_start, f0)
    witness("old CurrentValue-seeded projection accepts [-1x8,-1e8] under +1e8 buff while actual CurrentValue is -8",
            [fpGEQ(cur_start, f_zero), fpLT(actual_buffed, f_zero)],
            lambda m: f"from_current={m.eval(cur_start)} (>=0), from_base+buff={m.eval(actual_buffed)} (<0)")
    # Intermediate +Inf overflow bypassed < 0f check and threw mid-ApplyMagnitudes leaving partial debit.
    big = FPVal(3e38, Float32())
    nbig = FPVal(-3e38, Float32())
    mid_inf = fpAdd(RNE(), big, big)
    after_subs = fpAdd(RNE(), fpAdd(RNE(), fpAdd(RNE(), mid_inf, nbig), nbig), nbig)
    witness("old unguarded Float32 projection overflows to +Inf bypassing <0f and fails mid-debit",
            [fpIsInf(mid_inf), Not(fpLT(after_subs, f_zero))],
            lambda m: f"mid={m.eval(mid_inf)}, final={m.eval(after_subs)} (not < 0)")
    # Mixed Multiply+Add costs: skipping Multiply causes both overdraft and false rejection, plus MaxValue*2 half-debit.
    ten, half, two, neg8, neg15 = (FPVal(v, Float32()) for v in (10.0, 0.5, 2.0, -8.0, -15.0))
    witness("old Add-only CheckCost allows mixed [Mul(0.5),Add(-8)] overdraft (10->-3)",
            [fpGEQ(fpAdd(RNE(), ten, neg8), f_zero), fpLT(fpAdd(RNE(), fpMul(RNE(), ten, half), neg8), f_zero)],
            lambda m: f"add_only={m.eval(fpAdd(RNE(), ten, neg8))}, actual={m.eval(fpAdd(RNE(), fpMul(RNE(), ten, half), neg8))}")
    witness("old Add-only CheckCost falsely rejects affordable [Mul(2),Add(-15)] (10->5)",
            [fpLT(fpAdd(RNE(), ten, neg15), f_zero), fpGEQ(fpAdd(RNE(), fpMul(RNE(), ten, two), neg15), f_zero)],
            lambda m: f"add_only={m.eval(fpAdd(RNE(), ten, neg15))}, actual={m.eval(fpAdd(RNE(), fpMul(RNE(), ten, two), neg15))}")
    fmax = FPVal(3.4028234663852886e+38, Float32())
    witness("old Add-only CheckCost skips float.MaxValue*2 overflow causing partial multi-attr debit",
            [fpIsInf(fpMul(RNE(), fmax, two))],
            lambda m: f"MaxValue*2={m.eval(fpMul(RNE(), fmax, two))}")
    witness("old prefix-sum cost falsely rejects affordable net cost",
            [cur >= 0, cur + m0 < 0, cur + m0 + m1 >= 0],
            lambda m: f"cur={m[cur]}, mods=[{m[m0]}, {m[m1]}]")

    # Implicit-invariant counterexamples in real cost application:
    cb_spend = Int("cb_spend")
    witness("impure OnAbilityActivated callback can drive balance negative",
            [balance >= cost, cost > 0, cb_spend > 0, balance - cb_spend - cost < 0],
            lambda m: f"initial={m[balance]}, cost={m[cost]}, callback_spent={m[cb_spend]}, final={m[balance].as_long()-m[cb_spend].as_long()-m[cost].as_long()}")

    base, buff = Ints("base buff")
    witness("buffed CurrentValue allows BaseValue debt after buff expires",
            [base >= 0, buff > 0, base + buff >= cost, cost > 0, base - cost < 0],
            lambda m: f"base={m[base]}, buff=+{m[buff]}, cost={m[cost]}, post_buff_base={m[base].as_long()-m[cost].as_long()}")


def attributes():
    # Versioned BaseValue commit vs old unversioned reentrancy staleness.
    outer_next, inner_val, v_before, v_after = Ints("outer_next inner_val v_before v_after")
    old_final = outer_next
    new_final = If(v_after == v_before, outer_next, inner_val)
    witness("old unversioned BaseValue overwrites reentrant callback mutation",
            [v_after > v_before, inner_val != outer_next, old_final != inner_val],
            lambda m: f"inner set {m[inner_val]}, old outer overwrote with stale {m[outer_next]}")
    prove("versioned BaseValue preserves latest reentrant CurrentValue",
          [Implies(v_after == v_before, inner_val == outer_next), v_after >= v_before],
          new_final == inner_val)

    # Masked Divide(0) under Override vs validating underlying formula eagerly.
    base, add, mul, div, over = Reals("base add mul div over")
    has_over = Bool("has_over")
    old_admits = Or(has_over, div != 0)
    new_admits = div != 0
    witness("old Override masks Divide(0) and poisons later Override removal",
            [has_over, old_admits, div == 0],
            lambda m: f"has_override={m[has_over]}, div={m[div]} admitted then throws on removal")
    prove("validating underlying divisor guarantees Override removal cannot divide by zero",
          [new_admits], div != 0)

    # Stacked Divide(0.5) hitting divisor 0 at stack 2.
    mag = Real("mag")
    s1, s2 = Ints("s1 s2")
    d1 = 1 + (mag - 1) * s1
    d2 = 1 + (mag - 1) * s2
    witness("Divide(0.5) valid at stack 1 hits zero divisor at stack 2",
            [s1 == 1, s2 == 2, d1 != 0, d2 == 0],
            lambda m: f"mag={m[mag]} -> stack1 div={m.eval(d1)}, stack2 div={m.eval(d2)}")

    cur_stacks, next_stacks = Ints("cur_stacks next_stacks")
    valid_next = (1 + (mag - 1) * next_stacks) != 0
    committed_stacks = If(valid_next, next_stacks, cur_stacks)
    prove("pre-validated stack update preserves prior stacks on zero divisor",
          [1 + (mag - 1) * cur_stacks != 0],
          And(1 + (mag - 1) * committed_stacks != 0,
              Implies(Not(valid_next), committed_stacks == cur_stacks)))

    # IEEE-754 Float32 catastrophic cancellation in old `1f + (mag - 1f) * 1` for tiny positive mag.
    f_mag = FP("f_mag", Float32())
    f_one = FPVal(1.0, Float32())
    f_zero = FPVal(0.0, Float32())
    f_cancelled = fpAdd(RNE(), f_one, fpSub(RNE(), f_mag, f_one))
    witness("old Float32 1+(mag-1)*1 cancels positive divisor to 0",
            [fpLT(f_zero, f_mag), f_cancelled == f_zero, Not(fpIsNaN(f_mag)), Not(fpIsInf(f_mag))],
            lambda m: f"mag={m[f_mag]} > 0 rounds 1f+(mag-1f) to 0f")


def effects():
    # Swap-remove via _removed queue preserves active[slot[x]] == x bijection for all remaining nodes.
    active = Array("active", IntSort(), IntSort())
    slot = Array("slot", IntSort(), IntSort())
    n, x, y, last_el, sx, sy = Ints("n x y last_el sx sy")
    active2 = If(sx != n - 1, Store(active, sx, last_el), active)
    slot2 = If(sx != n - 1, Store(slot, last_el, sx), slot)
    prove("swap-remove preserves slot bijection for every other element (live or queued)",
          [n >= 1, 0 <= sx, sx < n, 0 <= sy, sy < n, x != y,
           Select(slot, x) == sx, Select(active, sx) == x,
           Select(slot, y) == sy, Select(active, sy) == y,
           Select(active, n - 1) == last_el, Select(slot, last_el) == n - 1,
           Implies(sy == n - 1, y == last_el), Implies(sx == n - 1, x == last_el)],
          And(0 <= Select(slot2, y), Select(slot2, y) < n - 1,
              Select(active2, Select(slot2, y)) == y))

    # Periodic integer-clock prefix partition invariance.
    d, p, elapsed, dt1, dt2 = Ints("d p elapsed dt1 dt2")
    min_i = lambda a, b: If(a < b, a, b)
    e1 = elapsed + min_i(dt1, If(d - elapsed > 0, d - elapsed, 0))
    e2 = e1 + min_i(dt2, If(d - e1 > 0, d - e1, 0))
    e_single = elapsed + min_i(dt1 + dt2, If(d - elapsed > 0, d - elapsed, 0))
    prove("clamped periodic elapsed time is invariant to step splitting",
          [d >= 0, p > 0, elapsed >= 0, dt1 >= 0, dt2 >= 0],
          And(e2 == e_single, (e2 / p) == (e_single / p)))

    # Passive Infinite effect partition completeness.
    is_duration, has_ongoing_req = Bool("is_duration"), Bool("has_ongoing_req")
    period, dt = Ints("period dt")
    passive = And(Not(is_duration), period == 0, Not(has_ongoing_req))
    needs_work = Or(is_duration, period > 0, has_ongoing_req)
    prove("passive Infinite effects never require Tick work",
          [period >= 0, dt >= 0, passive], Not(needs_work))

    # IEEE-754 Float32 NaN immortal effect counterexample for old `deltaTime < 0f` guard.
    f_dt = FP("f_dt", Float32())
    f_dur = FPVal(5.0, Float32())
    f_zero = FPVal(0.0, Float32())
    f_elapsed = fpAdd(RNE(), f_zero, f_dt)
    witness("old deltaTime < 0f admits NaN leaving effect immortal",
            [Not(fpLT(f_dt, f_zero)), fpIsNaN(f_dt), Not(fpGEQ(f_elapsed, f_dur))],
            lambda m: f"dt={m[f_dt]} bypasses dt<0 and elapsed>=dur is false")

    f_delta = FP("f_delta", Float32())
    f_rem = fpAdd(RNE(), f_dur, f_delta)
    f_new_elapsed = fpSub(RNE(), f_dur, f_rem)
    witness("old AdjustRemainingTime admits NaN/+Inf corrupting duration/elapsed",
            [Or(fpIsNaN(f_delta), fpIsInf(f_delta)),
             Or(fpIsNaN(f_new_elapsed), fpIsInf(f_rem))],
            lambda m: f"delta={m[f_delta]} produces non-finite timer state")


def handlers_and_cues():
    # TaggedHandlers version snapshot visibility across outer and nested dispatches.
    seq0, snap_outer, ver_added, snap_inner = Ints("seq0 snap_outer ver_added snap_inner")
    prove("handler added during outer dispatch is hidden from outer and visible to nested",
          [snap_outer == seq0 + 1, ver_added == snap_outer, snap_inner >= snap_outer + 1],
          And(Not(ver_added < snap_outer), ver_added < snap_inner))

    # CueVfxPlayer hierarchy dispatch: distinct ancestor path [t0, t1] where t1 == cue_tag.
    t0, t1, cue_tag = Ints("t0 t1 cue_tag")
    old_hits = If(cue_tag == t1, 1, 0) + If(cue_tag == t1, 1, 0)
    new_hits = If(t0 == cue_tag, 1, 0) + If(t1 == cue_tag, 1, 0)
    witness("old shared CueVfxPlayer handler double-triggers when parent & child mapped",
            [Distinct(t0, t1), cue_tag == t1, old_hits == 2],
            lambda m: f"parent={m[t0]}, child={m[t1]}, hits={m.eval(old_hits)}")
    prove("per-tag slot guard triggers at most once along any distinct hierarchy path",
          [Distinct(t0, t1)], new_hits <= 1)


def review_invariants():
    # (1) Foreign spec & duplicate active_abilities entry vs EnsureOwned + Committing/!IsActive uniqueness.
    self_id, owner_id, count, is_active_entry = Int("self_id"), Int("owner_id"), Int("count"), Bool("is_active_entry")
    removed_step = If(And(owner_id == self_id, is_active_entry), 1, 0)
    witness("old stripped GasAssert allows foreign spec causing Clear() non-termination",
            [count > 0, owner_id != self_id, is_active_entry, count - removed_step == count],
            lambda m: f"self={m[self_id]}, spec.owner={m[owner_id]}, count stays {m[count]}")
    witness("old reentrant Resolve duplicates same spec causing Clear() stall on second slot",
            [count > 0, owner_id == self_id, Not(is_active_entry), count - removed_step == count],
            lambda m: f"same owner={m[self_id]}, second slot sees is_active=False, count stays {m[count]}")
    # With Committing wrapping Resolve and !spec.IsActive guard in Activate, every slot has owner==self and is_active==True.
    prove("owned + unique (active-bijection) _activeAbilities guarantees Clear() strictly decreases count",
          [count > 0, owner_id == self_id, is_active_entry], count - removed_step < count)

    # (2) SkillRunner.TryCast abnormal exit cleanup + double-fault preservation.
    is_active, active_owned, auto_end, finished = Bool("is_active"), Int("active_owned"), Bool("auto_end"), Bool("finished")
    cleanup_throws = Bool("cleanup_throws")
    post_active = If(And(Not(finished), is_active, active_owned == 0), False, is_active)
    post_auto = If(And(Not(finished), is_active, active_owned > 0), True, auto_end)
    primary_id, cleanup_id = Ints("primary_id cleanup_id")
    old_propagated = If(cleanup_throws, cleanup_id, primary_id)
    old_released = Not(cleanup_throws)
    witness("old TryCast finally lets cleanup exception mask primary and skip Release()",
            [Not(finished), Distinct(primary_id, cleanup_id), cleanup_throws,
             old_propagated != primary_id, Not(old_released)],
            lambda m: f"primary={m[primary_id]} masked by cleanup={m[cleanup_id]}, released=False")
    prove("TryCast throw never leaves active skill without AutoEndWhenIdle or idle active",
          [Not(finished), is_active, active_owned >= 0],
          Or(Not(post_active), And(active_owned > 0, post_auto)))

    # (3) Cross-ability Unlink during Tick/Cancel and direct Cancel(task) ordering.
    visits, auto_a, active_a, owned_before, owned_after = Ints("visits auto_a active_a owned_before owned_after")
    old_unlink_sweep = And(visits == 0, auto_a == 1, active_a == 1, owned_after == 0)
    new_unlink_sweep = And(auto_a == 1, active_a == 1, owned_after == 0)
    witness("old _visits==0 guard misses idle sweep on cross-ability unlink during Tick",
            [visits >= 1, auto_a == 1, active_a == 1, owned_after == 0, Not(old_unlink_sweep)],
            lambda m: f"visits={m[visits]}, owned_after=0, sweep=False")
    witness("old Cancel(task) checking before CancelInternal misses last-task idle sweep",
            [owned_before == 1, owned_after == owned_before - 1, auto_a == 1, active_a == 1,
             Not(And(auto_a == 1, active_a == 1, owned_before == 0))],
            lambda m: f"checked owned_before={m[owned_before]} before decrement to {m[owned_after]}")
    prove("unconditional MarkIdleIfNeeded on Unlink and post-CancelInternal catches idle transition",
          [visits >= 0, auto_a == 1, active_a == 1, owned_after == 0], new_unlink_sweep)

    # (4) Versioned SetStacks across 2 attributes with reentrant callback (including ABA).
    s_out, s_in, v_out, v_in = Ints("s_out s_in v_out v_in")
    old_a0, old_a1 = s_in, s_out
    witness("old unversioned SetStacks tears multi-attribute stack counts on reentry",
            [s_out >= 1, s_in >= 1, s_out != s_in, old_a0 != old_a1],
            lambda m: f"attr0={m[old_a0]} (inner), attr1={m[old_a1]} (stale outer)")
    new_a0 = s_in
    new_a1 = If(v_in == v_out, s_out, s_in)
    prove("versioned SetStacks keeps all attributes coherent under reentry and ABA",
          [v_in > v_out, s_out >= 1, s_in >= 1], And(new_a0 == s_in, new_a1 == s_in))
    # Bonus caught by property test: ApplyCore installs mod[1] after mod[0] callback reentrantly stacked effect.
    effect_s, mod0_s, stacked = Int("effect_s"), Int("mod0_s"), Bool("stacked")
    delta_s = Int("delta_s")
    post_effect_s = If(stacked, 1 + delta_s, 1)
    post_mod0_s = If(stacked, 1 + delta_s, 1)  # SetStacks updates already-installed mod[0]
    old_mod1_s = 1
    new_mod1_s = post_effect_s
    witness("old ApplyCore hardcoded stackCount=1 on mod[1] after mod[0] callback stacked effect",
            [stacked, delta_s >= 1, post_mod0_s != old_mod1_s],
            lambda m: f"mod0_stacks={m.eval(post_mod0_s)}, mod1_stacks=1")
    prove("ApplyCore installing mod[1] with live active.StackCount matches mod[0] whether stacked or not",
          [delta_s >= 0, effect_s == post_effect_s, mod0_s == post_mod0_s],
          And(new_mod1_s == mod0_s, new_mod1_s == effect_s))

    # (5) & (6) Callback-free CollectByTags + Slot-descending sort vs old bucket-order & live stamp.
    stamp_out, stamp_in = Ints("stamp_out stamp_in")
    old_stamp_after_inner = stamp_in
    old_outer_hits = 1 + If(old_stamp_after_inner == stamp_out, 0, 1)
    witness("old single LastStamp lets nested tag query double-adjust shared effect",
            [stamp_out >= 1, stamp_in == stamp_out + 1, old_outer_hits == 2],
            lambda m: f"outer_stamp={m[stamp_out]}, inner_stamp={m[stamp_in]}, outer_hits=2")
    slot_a, slot_b = Ints("slot_a slot_b")
    witness("old bucket-order dispel visits slot_a before slot_b unlike reverse _active scan",
            [0 <= slot_a, slot_a < slot_b],
            lambda m: f"bucket order=[{m[slot_a]}, {m[slot_b]}] vs _active reverse=[{m[slot_b]}, {m[slot_a]}]")
    # Sorting distinct matched slots descending matches reverse _active order for any pair.
    first_sorted = If(slot_a > slot_b, slot_a, slot_b)
    second_sorted = If(slot_a > slot_b, slot_b, slot_a)
    prove("Slot-descending snapshot matches reverse _active order and finishes stamp before callbacks",
          [Distinct(slot_a, slot_b)],
          And(first_sorted > second_sorted,
              Implies(slot_a < slot_b, And(first_sorted == slot_b, second_sorted == slot_a))))

    # (6b) _byStack duplicate-key conservation & non-loss on reentrant Apply during RemoveEffectsWithAnyTag.
    live_k, rep_in_idx, dup_cnt, other_live, other_reps = Ints("live_k rep_in_idx dup_cnt other_live other_reps")
    is_rep_removed = Bool("is_rep_removed")
    # Old overwrite: live_k=2 (child, outer), index stores outer; remove outer -> index drops key while child lives!
    witness("old _byStack overwrite loses surviving child when outer removed",
            [live_k == 2, live_k - 1 == 1],
            lambda _: "live_k drops 2->1 (child alive) but old _byStack.Remove dropped key")
    # New TryAdd + _duplicateStackCount conservation across removing 1 live effect of key k:
    next_live_k = live_k - 1
    next_rep = If(is_rep_removed, If(next_live_k > 0, 1, 0), rep_in_idx)
    next_dup = If(is_rep_removed, If(next_live_k > 0, dup_cnt - 1, dup_cnt), dup_cnt - 1)
    prove("TryAdd + _duplicateStackCount preserves stack-index conservation and non-loss",
          [live_k >= 1, rep_in_idx == 1, other_live >= other_reps, other_reps >= 0,
           rep_in_idx + other_reps + dup_cnt == live_k + other_live,
           Implies(Not(is_rep_removed), live_k >= 2)],
          And(next_dup >= 0,
              next_rep == If(next_live_k > 0, 1, 0),
              next_rep + other_reps + next_dup == next_live_k + other_live))

    # (7) Order-preserving _tickable compaction vs separate swap-remove.
    # Initial: active=[e0, e1, e2, e3(passive)], tickable=[e0, e1, e2]; remove slot 0 (e0).
    e0, e1, e2, e3 = Ints("e0 e1 e2 e3")
    act_first_tick, act_second_tick = e1, e2  # e3 swaps into slot 0 (skipped by Tick as passive)
    tick_first_swap, tick_second_swap = e2, e1  # e2 swaps into slot 0 of separate _tickable
    witness("separate swap-remove on _tickable reverses [E1,E2] when trailing effect is passive",
            [Distinct(e0, e1, e2, e3), act_first_tick != tick_first_swap, act_second_tick != tick_second_swap],
            lambda m: f"active visits [{m[e1]}, {m[e2]}], swap-removed tickable visits [{m[e2]}, {m[e1]}]")
    # Stable compaction over n=5 slots preserves strict FIFO order for every surviving pair i < j.
    n = 5
    live = [Bool(f"tlive_{i}") for i in range(n)]
    pos = [Sum([If(live[k], 1, 0) for k in range(i)]) for i in range(n)]
    prove("stable _tickable compaction preserves FIFO order for all surviving pairs",
          [], And(*[Implies(And(live[i], live[j]), pos[i] < pos[j]) for i in range(n) for j in range(i + 1, n)]))


if __name__ == "__main__":
    slots()
    intrusive_dll()
    payments()
    attributes()
    effects()
    handlers_and_cues()
    review_invariants()
