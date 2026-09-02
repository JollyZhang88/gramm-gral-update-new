# Exact-time 3-D snapshots

`SnapshotSamplingMode=ExactTime` separates the meteorological forcing window
(`TAUS`), the adaptive particle integration step (`idt`), and the snapshot
clock. A frame is an instantaneous particle-state box concentration, not a
time average.

For the standard 1 Hz configuration, `frame_000001.g3df` is sampled at exactly
`t=1 s`, after particles released at `t=0` have been integrated for one second.
An event released exactly at `t=n s` is inserted before frame `n` is sampled.
Frames are written after the meteorological particle batch has completed; this
write delay does not change their simulation-time labels.

## Configuration

Add the following to `GRAL_3D_Snapshots.txt`:

```text
Enable3DSnapshots=true
SnapshotSamplingMode=ExactTime
SnapshotIntervalSeconds=1
SnapshotFirstTimeSeconds=1
SnapshotEndSeconds=300
SnapshotIncludeInitialFrame=false
SnapshotOutputFormat=CompactSeries
SnapshotOutputDir=3D_Snapshots
SnapshotWriterQueueCapacity=2
SnapshotAccumulatorMemoryMB=1024
SnapshotUseSourceGroupSum=true
EmissionEventsFile=GRAL_Emission_Events.csv
ExactTimeMaxIntegrationStepSeconds=0.5
```

Exact-time mode requires transient continuous-trajectory operation, a fresh
run (`IWETstart=1`), and a finite positive `TAUS`. There is no 300 s minimum or
hard-coded frame count. The total simulated duration is `TAUS` multiplied by
the number of meteorological time-series rows. The output directory must be
empty or absent; existing output is never overwritten. Set
`Enable3DSnapshots=false` to benchmark the same event-clock particle
integration without the concentration accumulator. Setting
`SnapshotSamplingMode` to another mode retains the legacy release and snapshot
behavior.

`ExactTimeMaxIntegrationStepSeconds` is used only by `ExactTime`. It defaults
to `0.5 s`, accepts a finite value in `(0, 0.5]`, and is the control used for
the `0.5/0.25/0.125 s` integration-step convergence gate. With
`DenseColumnCouplingMode=SynchronizedInstantaneous`, the same value is also
the DenseColumn rebuild interval; there is no second physical time-step
parameter.

## Synchronized dense-column coupling

`densegas.cfg` defaults to the historical behavior:

```text
DenseColumnCouplingMode = LegacyOnline
```

Deterministic ExactTime dense-gas cases must explicitly select:

```text
DenseColumnCouplingMode = SynchronizedInstantaneous
```

The synchronized v1 interface additionally requires `GasBuoyancyMode=1`,
`reproducible=1`, `DenseColumnSmooth3x3=true`, and the ExactTime/continuous
trajectory settings above. The complete physical and deterministic contract
is documented in `DENSE_COLUMN_SYNCHRONIZATION.md`.

## Emission events

Create `GRAL_Emission_Events.csv`:

```text
event_id,source_type,source_id,mode,start_s,end_s,total_mass_kg,rate_kg_s,particle_count
E001,Volume,1,instant_mass,0,,1.0,,30000
E002,Volume,1,constant_rate,20,30,,0.1,50000
```

- `source_type` is `Point`, `Portal`, `Line`, `Area`, or `Volume`.
- `source_id` is the one-based index in the corresponding GRAL source file.
- `instant_mass` releases `total_mass_kg` at `start_s`.
- `constant_rate` releases `rate_kg_s * (end_s-start_s)` over
  `[start_s,end_s)`; particle release times use midpoint-stratified sampling.
- `particle_count` controls Monte Carlo resolution only. It does not change
  event mass.
- In `ExactTime` mode this CSV is the only release-time schedule. Startup fails
  if `emissions_timeseries.txt` is present in the run directory.

## Output and checks

The compact series contains `series.json`, one `geometry.g3dgeo`,
`frames/frame_*.g3df`, `index.csv`, and `run_summary.json`. Concentrations are
stored as `float32` in `ug/m3`; accumulation and mass checks use `double`.
Every frame is written, including an empty frame. The configured memory limit
is a hard failure boundary and never triggers concentration filtering.

Validate all frames and their stored mass checks:

```text
GRAL.exe snapshots validate --input 3D_Snapshots
```

Convert the compact series to the existing zipped C3D layout:

```text
GRAL.exe snapshots convert --input 3D_Snapshots --output 3D_Snapshots_C3D
```

Run the built-in event-clock, 300-frame, mass, compact-format, and C3D tests:

```text
GRAL.exe snapshots selftest
```

Run the instantaneous-column analytic, phase-routing, causal-clock,
arbitrary-duration and compensated-reduction tests:

```text
GRAL.exe dense-column selftest
```

Run the Lee inertia, uncapped adaptive-CFL, sliced-state and ParticlePuff
normalization/output tests:

```text
GRAL.exe dense-gas selftest
```

In synchronized mode, all existing particles are advanced to the same global
boundary before the immutable column and frame are published. The asynchronous
writer receives an already ordered immutable frame and cannot change particle
integration.
