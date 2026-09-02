# Synchronized instantaneous DenseColumn

## Interface and compatibility

`DenseColumnCouplingMode` has two values:

- `LegacyOnline` is the default and preserves the historical online,
  mass-time accumulated column behavior.
- `SynchronizedInstantaneous` enables the global time-layer particle driver,
  instantaneous particle-count column, and fixed-order deterministic output
  reductions.

Synchronized v1 requires transient mode, `SnapshotSamplingMode=ExactTime`,
`ContinuousTraj=true`, `reproducible=1`, `GasBuoyancyMode=1`, and
`DenseColumnSmooth3x3=true`. `ExactTimeMaxIntegrationStepSeconds` must be finite
and in `(0, 0.5]`; it controls both the maximum integration step and the column
rebuild interval. Durations such as 2, 300, 600, and 1200 s use the same code
path and no duration-specific frame constants.

`LegacyOnline + reproducible=1 + Max_Proc>1 + GasBuoyancyMode=1` is rejected by
a read-only preflight before GRAL creates, truncates, or deletes any output.
Use synchronized mode or `Max_Proc=1`.

## Locked physical definition

The synchronized baseline follows the particle-column definition reported by
Anfossi et al. in the
[HARMO11 source material](https://www.harmo.org/Conferences/Proceedings/_Cambridge/publishedSections/PPT/H11-192_Anfossi.pdf)
and the [formal paper](https://doi.org/10.1016/j.atmosenv.2009.11.041): column
height and bulk density are particle-number averages.

At a published time `t`, a particle contributes only if it has been released,
is still active, has finite positive mass, is inside the horizontal domain,
and its phase is not `Neutral`. For each raw horizontal cell:

```text
count = number of contributing particles
H = sum(height above local terrain) / count
rhoBulk = sum(particle rhoBulk) / count
```

The 3x3 option pools the raw sums and particle counts from all nine cells and
then divides. It never averages nine already-divided cell means. This 3x3
smoothing is an explicitly documented engineering extension for the 2 m grid
and finite particle count; it is not claimed as an Anfossi equation.

Phase routing is fixed:

- `Descent` uses the particle's own five-equation `cloudDepth/rhoBulk` state for
  negative-buoyancy descent and does not read collective horizontal spreading.
- `GroundSpread`, or any non-neutral particle with `hitGroundOnce=true`, uses
  the same-time published collective `H/rhoBulk` for horizontal gravity
  spreading.
- `Neutral` is excluded from the column and all dense-gas feedback is cleared.
- Missing valid collective data uses the existing particle-local values and
  increments the deterministic fallback counter.

## Time ordering and state persistence

One compiler-backed `ParticleIntegrationState` coroutine is created per
released particle and retained for its lifetime. Coordinates, mass, physical
clock, age, RNG state, turbulent velocities, DenseGasState, reflections,
deposition, tunnel/trapping loops, source momentum, and Hurley locals therefore
continue across synchronized calls without reinitialization or extra random
draws.

Global boundaries are the sorted union of the fixed synchronization clock,
emission-event times, requested snapshot times, meteorological boundaries, and
the final time. Every boundary executes in this order:

1. advance particles that already exist;
2. apply releases at that exact time;
3. build and atomically publish the immutable instantaneous column;
4. record the exact-time frame;
5. hash the ordered particle and raw column state.

The published column is read-only during particle advancement. A new snapshot
is built separately and becomes visible only after every active particle has
reached the boundary.

## Cross-core deterministic reductions

Particle IDs map permanently to 64 logical partitions. Each partition visits
IDs in ascending order; `Max_Proc` changes only how many partitions execute at
once. Partition dictionaries are sorted before merging and partitions merge
from 0 through 63.

The particle kernel writes deposition, horizontal and transient concentration
fields, source-group mass, receptors, maxima, and run counters to
partition-local compensated-double accumulators. Compact frames are built from
particle-ID-ordered records. Values are converted to float only when the GRAL
storage/output boundary requires it. ZIP timestamps and elapsed time are not
part of numerical comparisons.

`determinism_manifest.json` format version 2 records configuration and, for
every global layer, SHA-256 hashes of ordered core particle state and raw
DenseColumn sums/counts, an optional ExactTime receptor-frame hash, minimum
internal step, physical gravity-speed maximum, Lee factor/Ri statistics, CFL
limit count, active/contributing particle counts, and layer/cumulative
local-fallback counts.  Particle and column hash semantics are unchanged.
An exception writes an aborted manifest; successful finalization marks it
complete.

Startup and completion logs plus `gral_build_fingerprint.txt` record coupling
mode, effective step, total duration, `ParticleCount`, 3x3 smoothing, 64 logical
partitions, actual `Max_Proc`, cross-core status, and fallback count.

## External checks

```text
GRAL.exe dense-column selftest
GRAL.exe dense-gas selftest
GRAL.exe snapshots selftest
GRAL.exe snapshots validate --input 3D_Snapshots
GRAL.exe snapshots convert --input 3D_Snapshots --output 3D_Snapshots_C3D
```

Passing these source/interface checks is necessary but not sufficient for a
physically validated Trial 008 result. Do not create `VALIDATED.json` or start
the 36-case calibration until serial compatibility, synchronized self-repeat,
cross-core, diagnostics non-perturbation, snapshot on/off, mass, and integration
step convergence gates have all passed on the declared case budget.

The opt-in Lee inertia, uncapped adaptive CFL and ParticlePuff receptor operator
are documented in `ANFOSSI_LEE_DENSE_GAS.md`.
