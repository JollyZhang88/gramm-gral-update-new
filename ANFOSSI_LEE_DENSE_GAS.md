# Anfossi-Lee opt-in dense-gas modes

## Status and scope

This branch adds three independent opt-in extensions around the synchronized
instantaneous Anfossi baseline.  All defaults retain the 20260825 behavior.
Passing source self-tests is an engineering result, not evidence that Trial 008
meets the scientific validation thresholds.  Case construction and all Trial
008 outputs belong in the separate `Trial 008-0824/Computation` project.

The first release implements:

- Lee-style mean-wind inertia;
- physical gravity-spreading speed with an adaptive CFL integration step and
  no velocity clipping;
- Lee/PARTPUFF ExactTime receptor sampling as an observation operator.

It does not implement Lee's three-dimensional density/pressure-gradient field,
dynamic gravity velocity or local-gradient Richardson turbulence suppression.
Those are a pre-registered second phase, triggered only if the first release
passes all engineering gates but fails at least one held-out scientific gate.

## Configuration and startup protection

The legacy defaults are:

```ini
DenseMeanAdvectionMode = AmbientFull
DenseInertiaCoefficient = 0.70
DenseGravityNumericsMode = LegacyVelocityCap
DenseGravityCfl = 0.50
DenseUgAbortLimit = 50.0
DenseReceptorSamplingMode = LegacyCellResidence
```

The fixed Trial 008 first-release candidate is:

```ini
DenseColumnCouplingMode = SynchronizedInstantaneous
DenseMeanAdvectionMode = Lee2007Inertia
DenseInertiaCoefficient = 0.70
DenseGravityNumericsMode = AdaptiveCfl
DenseGravityCfl = 0.50
DenseUgAbortLimit = 50.0
DenseSpreadFactor = 1.0
DenseReceptorSamplingMode = ParticlePuffExactTime
GasBuoyancyMode = 1
```

`DenseInertiaCoefficient=0.80` is a pre-registered sensitivity value, not a
continuously fitted parameter.  Any opt-in extension requires transient mode,
`SnapshotSamplingMode=ExactTime`, `ContinuousTraj=true`, `reproducible=1`,
`GasBuoyancyMode=1`, and
`DenseColumnCouplingMode=SynchronizedInstantaneous`.  Non-finite values,
`DenseInertiaCoefficient` outside `[0,1]`, or `DenseGravityCfl` outside
`(0,0.5]` fail during the read-only preflight before output creation.

`ParticlePuffExactTime` additionally requires at least one valid receptor.  A
pre-existing `Receptor_ExactTime.tsv` is never overwritten; use a new run
directory.

## Lee mean-wind inertia

For bulk density `rho`, ambient density `rho_a`, dense depth `H`, and friction
velocity `u_*`, the pure kernel evaluates

```text
g'  = g (rho - rho_a) / rho_a
Ri* = g' H / u_*^2
fU  = CI + (1-CI)/(1+Ri*)
```

`u_*=0` with `g'H>0` is the analytic `Ri* -> infinity` limit.  A `Descent`
particle uses its own `rhoBulk/cloudDepth`; a `GroundSpread` particle, including
every non-neutral particle with `hitGroundOnce=true`, uses the published
same-time column.  `Neutral` uses `fU=1`.  Only ambient horizontal mean wind is
multiplied by `fU`; turbulent velocities, turbulence parameters and RNG state
are unchanged.  `CI=1` restores both mean-wind components bit-for-bit.

Once `hitGroundOnce=true`, phase routing cannot return the particle to
`Descent` after a reflection.

## Adaptive gravity CFL

`AdaptiveCfl` evaluates the physical spreading velocity without using
`DenseUgMax` or a grid/time-step velocity cap:

```text
UgPhys = DenseSpreadFactor sqrt(2 g B H)
dtCfl  = DenseGravityCfl min(dx,dy) /
         (|U_dense_mean| + |u'_horizontal| + UgPhys)
dt     = min(dt_turbulence, dtCfl, dt_ExactTime_boundary)
```

The immutable DenseColumn input is resolved once at the beginning of the
internal step and is shared by inertia, CFL and spreading calculations.  CFL
may add internal substeps but cannot rebuild the column between global layers.
Consequently `UgPhys` is independent of the selected 0.5/0.25/0.125 s maximum
integration step.  A value above `DenseUgAbortLimit` aborts with the physical
value recorded; it is never silently clipped.  The CFL calculation is a pure
function and draws no random number.

## ParticlePuff ExactTime observation operator

The implementation follows equations (21)-(23) of Lee, Kim and Ko (2007),
"A new Lagrangian stochastic model for the gravity-slumping/spreading motion
of a dense gas", Atmospheric Environment 41, 7874-7886,
[doi:10.1016/j.atmosenv.2007.06.007](https://doi.org/10.1016/j.atmosenv.2007.06.007).

Each particle starts with `sigma_x^2=sigma_y^2=sigma_z^2=0`.  For component
`i`, local turbulence variance and dissipation advance the puff at every
internal step:

```text
TL_i = 2 <u_i^2> / (C0_i epsilon)
d(sigma_i^2) = 2 <u_i^2> TL_i dt
               [1-exp(-(t+dt/2)/TL_i)]
```

At an ExactTime boundary, a normalized three-dimensional Gaussian kernel is
evaluated at every receptor.  The vertical factor is the sum of the direct
Gaussian and its ground image.  Its integral over all horizontal space and
`z>=0` is exactly one, so the integrated kernel mass equals particle mass.  A
fixed `1e-12 m2` variance floor provides a finite, normalized representation at
zero age; it is a numerical singularity guard, not a calibration parameter.
ParticlePuff uses the unmodified height above ground read from `Receptor.dat`;
the legacy half-grid-layer height adjustment remains confined to the legacy
cell-residence operator.

Boundary order is:

1. advance existing particles;
2. apply releases at this exact time;
3. publish the instantaneous DenseColumn;
4. write ExactTime particle and ParticlePuff observations;
5. hash ordered state.

`Receptor_ExactTime.tsv` is sorted by `time_s`, one-based `receptor_id`, then
real `source_group`.  It contains both `concentration_kg_m3` and
`concentration_ug_m3`.  Particle contributions are accumulated in increasing
particle-ID order with compensated double summation.  The operator never
feeds back to trajectories, Compact/C3D/GRZ fields, DenseColumn state or RNG.

## Determinism manifest and diagnostics

Manifest format version 2 records the three modes and all effective parameters.
Each global layer contains:

- unchanged-semantics particle and raw DenseColumn SHA-256 hashes;
- `receptor_frame_sha256` at receptor sampling times;
- minimum internal step and maximum physical gravity speed;
- Lee wind-factor minimum, particle-step mean and maximum;
- finite `Ri*` range plus an explicit infinity marker;
- CFL-limited step count;
- layer and cumulative local-column fallback counts;
- active and DenseColumn-contributing particle counts.

All layer statistics use particle-owned storage followed by increasing-ID
reduction.  They are collected regardless of `DenseDiagEnabled`, so toggling
diagnostic file output cannot select a physical path.

## Source checks and Trial 008 gates

Run all three source interfaces:

```powershell
GRAL.exe dense-gas selftest
GRAL.exe dense-column selftest
GRAL.exe snapshots selftest
```

Then build the independent Trial 008 A0-A8 matrix in a new directory under
`Trial 008-0824/Computation`.  Hold source, meteorology, frozen domain, mesh,
sensor coordinates and output semantics fixed.  Use `TAUS=300 s`, one
meteorological row, an instantaneous `t=0` release and frames `t=1..300 s`.

Engineering acceptance precedes scientific comparison: mass error at most
`1e-5`, no NaN/Infinity or velocity clipping, identical per-layer hashes for
`Max_Proc=1/2/63`, adjacent-step changes at most 5%, and particle-count
convergence at most 5%.  Only after these pass may the pre-registered held-out
sensors be assessed against FAC2, FB, NMSE and peak-time gates.  Do not create
`VALIDATED.json` until engineering, held-out and external-sensor validation all
pass.
