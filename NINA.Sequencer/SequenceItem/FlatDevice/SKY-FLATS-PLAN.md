# Twilight sky flats implementation plan

Give the Flat Wizard and Advanced Sequencer one acquisition engine that can time a dusk or dawn session, point the mount, and choose the next requested filter. Give observers a standalone **Trained Sky Flats** facility that learns from both entry points. A user can start with an untrained profile and arbitrary filter names.

The implementation is available in the Flat Wizard and the **Twilight Sky Flats Session** instruction. The verification plan below includes observing-site checks that require real twilight and equipment.

## User experience

| Surface | Proposed behavior |
| --- | --- |
| Equipment profile | Offer **Luminance / Clear**, **Broadband**, **Narrowband**, and **Opaque** in an optional **Filter type** dropdown. A blank value is valid and eligible for metering. Opaque slots are excluded from flats. Optional dark and bias rotation holds the opaque slot across consecutive exposures and restores the original position when the series ends. Store the hint on the filter so both entry points see the same value. |
| Flat Wizard | In Sky Flats mode, use the selected filter or the checked filters and their capture settings. Always run a timed session and slew opposite the Sun. Show a Dusk or Dawn selector and the twilight settings. Hide the manual zenith controls. Use listed filter order unless automatic selection is enabled. Show the next action, its reason, and saved/requested counts per filter. |
| Advanced Sequencer | Add a **Twilight Sky Flats Session** instruction with a filter list, requested counts, camera settings, twilight phase, solar bounds, and pointing and ordering choices. Keep the existing **Twilight Sky Flats** single-filter instruction loadable and usable with its current behavior by default. |
| Trained Sky Flats | Provide a dedicated view reachable from the Flat Wizard with no panel connected. Show tonight’s predicted local times and solar altitudes for the selected filters, the exposure to try next, and which estimates come from measurements or type hints. Display the number of observed nights and allow an optional session note. Show the active profile’s recorded exposure ranges, measured edges and notes in Equipment → Filter Wheel whenever training data exists, including while disconnected. |

## Commit boundaries

Give **each confirmed bug in existing logic its own commit**. Include the failing regression test, the smallest fix, and its verification in that commit. Follow it with separate behavior-preserving extraction and feature commits. Apply this rule to defects discovered at any stage. If a defect surfaces during a feature change, isolate the reproduction against the pre-feature code and land its fix before continuing the dependent change.

| Candidate fix commit | Reproduction and boundary |
| --- | --- |
| `Await sky-flat dithers before the next exposure` | Hold a simulated dither or settle open. Verify the existing single-filter loop blocks the next capture and any re-metering exposure. Cover the transition after the first accepted probe. |
| `Isolate sky-flat exposure history per predictor` | Interleave two existing predictors. Verify that constructing or updating the second cannot erase or change the first predictor’s history. |
| `Propagate failed telescope slews to callers` | Have a connected telescope return false from its slew. Verify the mediator reports failure. Audit existing callers and isolate any independently confirmed caller defect in its own fix commit. |

Required dome alignment before an automated sky exposure, per-frame save confirmation, and resuming per-filter quotas are new session requirements. Implement each in feature work against the appropriate contract. Preserve the existing best-effort dome synchronization policy for callers that request it.

## Implementation stages

### 1. Extract the single-filter capture operation

Start in [SkyFlat](SkyFlat.cs). Extract cancellable operations for metering and capturing one flat, shared by the existing instruction and a new session controller in `NINA.Sequencer`. Keep raw-image mean ADU, bit-depth scaling, histogram tolerance, target naming, FLAT metadata, and the existing imaging pipeline. An acceptable full-frame probe can satisfy one requested flat.

Build on the isolated predictor and dither fixes above. The new controller owns each filter’s predictor and outstanding count so switching away and back or retrying a partial session preserves progress. Give the scheduler distinct outcomes for an accepted measurement, a too-bright or too-dim measurement, an equipment failure, and a save failure.

The current save call completes on queue admission. For the new session, provide a per-frame completion result through the existing save pipeline, correlated to that frame through final file creation, cancellation, or failure. Keep the existing enqueue API for its callers. Reserve a pending frame against its filter quota and credit it once on successful save. Drain or reconcile pending saves before reporting totals or retrying. [Image save controller](../../../NINA/ViewModel/ImageSaveController.cs)

**Exit check.** Existing single-filter tests pass. Two interleaved filters retain independent predictors and counts. A delayed dither blocks the next probe, and a delayed disk failure cannot produce a successful flat in the session summary. [Current capture tests](../../../NINA.Test/Sequencer/SequenceItem/FlatDevice/SkyFlatTest.cs)

### 2. Define profile settings and session inputs

Add the nullable type hint and a persistent identity for the configured filter. Resolve its current wheel slot at run time. Renaming or reordering the same filter should retain training. Replacing it should start a fresh history. Support a single unfiltered camera configuration. Add typed, optional sky-flat settings and a bounded training collection under the profile’s flat-wizard settings, with change notifications and empty defaults for existing profiles. Keep panel training in its existing profile section. [Filter model](../../../NINA.Core/Model/Equipment/FilterInfo.cs) · [Profile model](../../../NINA.Profile/Profile.cs) · [Panel training](../../../NINA.Profile/FlatDeviceSettings.cs)

Build a session request from the selected configurations, per-filter target ADU and tolerance, gain, offset, binning, readout mode, min/max exposure and count. Snapshot the profile, observer location, twilight phase, signed solar-altitude bounds, and pointing policy at start. Intersect requested exposure ranges with the camera’s supported range and increments. On a profile or equipment change during a run, stop active work and associate completed observations with the originating configuration.

**Exit check.** Load an older profile, edit and reload each of the three choices, and round-trip an unclassified filter. Reorder, rename, replace, and switch profiles. Verify that both existing trained panel instructions still retrieve the same entries.

### 3. Compute the twilight window

Use the observatory latitude, longitude, elevation, and a testable UTC clock. Reuse NINA’s solar ephemeris and altitude-crossing calculations. Use the geometric altitude of the Sun’s center for both live comparisons and predictions, including at 0°. Derive dawn or dusk from the direction of altitude change. Let the user configure upper and lower limits on either side of the horizon. Display local times at the UI boundary. [Solar calculations](../../../NINA.Astrometry/AstroUtil.cs) · [Altitude crossings](../../../NINA.Astrometry/RiseAndSet/SunCustomRiseAndSet.cs) · [Existing sequencer wait](../Utility/WaitForSunAltitude.cs)

Bind an armed run to one occurrence of the requested twilight. If already inside it, assess the selected filters immediately. Before it opens, estimate the first useful probe and budget time for wheel movement, slewing, dome alignment, and settling. With no history, begin probing at the configured entry bound. At high latitudes, handle a twilight that only enters part of the allowed range, changes direction within it, or never reaches it. Give each wait a cancellation path and an end within the selected occurrence.

| Reliable measurement for one filter | Dusk, sky darkening | Dawn, sky brightening |
| --- | --- | --- |
| Above ADU tolerance at the shortest allowed exposure | Revisit later | Confirm that its window has passed |
| Target reachable within its exposure range | Eligible now | Eligible now |
| Below ADU tolerance at the longest allowed exposure | Confirm that its window has passed | Revisit later |

The usable session window is the union of the requested filters’ windows within the configured bounds. Preserve gaps between them. When no filter is eligible now, wait for the next plausible opportunity or meter an unknown candidate. Confirm anomalous or adverse readings with bounded repeat measurements before declaring a window exhausted. End on quota completion, the solar limit or end of the selected twilight, or confirmed exhaustion of all unfinished filters. Report the reason and all shortfalls.

### 4. Orchestrate mount pointing

In automatic mode compute `flat azimuth = (solar azimuth + 180°) mod 360°` at the intended slew time. Start with an adjustable nominal altitude of 75°. This is a starting point to validate on the instrument. Wei et al. describe 75° and pyobs uses 80°. Recompute the target between exposures and recenter when angular separation exceeds the configured tolerance. Use true sky separation so azimuth wrap and proximity to the zenith behave correctly. [Wei et al., section 5](https://arxiv.org/html/1407.8283) · [pyobs, section 3.3.2](https://www.frontiersin.org/journals/astronomy-and-space-sciences/articles/10.3389/fspas.2022.891486/full)

Use the telescope mediator’s native Alt/Az path when available and convert to the mount’s equatorial epoch at slew time otherwise. Check the configured horizon, mount state and applicable enclosure and safety state before motion and shutter opening. Consume the verified mount result and verify alignment when the observatory requires a synchronized dome. Coordinate with existing dome following and settle handling to avoid duplicate slews. [Slew instruction](../Telescope/SlewScopeToAltAz.cs) · [Mount and dome coordination](../../../NINA.WPF.Base/ViewModel/Equipment/Telescope/TelescopeVM.cs)

Give one operation at a time ownership of mount motion. Apply an explicit tracking policy compatible with the mount and optional pulse dithering. Record any guiding or tracking state the session changes. On completion hand off the final pointing to the caller. On interruption, release session-owned work and defer recovery to the configured safety or sequence handler. The Advanced Sequencer’s current-pointing mode should remain usable without a mount when dithering is disabled.

### 5. Schedule filters and learn from sky measurements

1. **Bootstrap.** At dusk try Narrowband, Broadband, then Luminance / Clear. Reverse that order at dawn. Use configured list order for initial ties and give unclassified filters a metering opportunity. Never infer throughput from a name. Offer listed order as an explicit user choice. When a filter is too bright at its minimum exposure, postpone filters of higher types with matching camera settings; when too dim at its maximum, postpone lower types.
2. **Predict and meter.** Estimate the exposure needed to reach the configured target at the next shutter opening. Start with a bounded metering exposure. With enough reliable observations spanning different solar altitudes, fit the logarithm of target exposure against solar altitude for matching filters, camera settings, target signal, and twilight phase. Use the current night’s measurements to update the estimate. Reject nonfinite or implausible fits and fall back to metering. Account for time spent exposing, downloading, switching, slewing, and settling. Published coefficients are instrument-specific. [pyobs flat-field measurements](https://www.frontiersin.org/journals/astronomy-and-space-sciences/articles/10.3389/fspas.2022.891486/full)
3. **Choose.** Among feasible unfinished filters, give priority to the one with the least time to spare. Subtract the time needed for its remaining frames and overhead from the predicted time until its window closes. Keep the current filter when switching would consume the advantage. For example, at dusk with equal quotas and 10-second exposure ceilings, a filter already needing 8 seconds usually takes precedence over one needing 3 seconds. Reevaluate after a frame, a meaningful sky change, or a move. Predictions order candidates. Metered counts decide acceptance.
4. **Record.** For reliable probes and accepted flats, store session and frame identity, UTC shutter time, solar altitude, dawn/dusk, actual exposure and camera settings, bit depth, measured and target ADU, limits, pointing context, and outcome. Keep compact observations across several nights per profile, site, and equipment configuration. Batch updates and deduplicate on retry. Show or reset a filter’s history when its optical setup changes.
5. **Learn the edges.** A too-bright minimum exposure followed by an acceptable dusk flat brackets the opening. An acceptable dusk flat followed by a confirmed too-dim maximum brackets the closing. Reverse the boundary tests at dawn. A late start, a filled quota, a cloud transient, a cancellation, or a device failure can leave an edge unknown. Record that uncertainty. Recompute tonight’s prediction for the selected filters and current exposure limits, and use live metering to verify it.

### 6. Connect both entry points

Register the shared controller factory in application DI and expose it to the sequencer through its MEF composition path. Give each run its own state and serialize access to the same camera, wheel and mount across concurrent sky sessions. Route Wizard sky sessions directly through the controller, taking the existing capture block and honoring pause, cancellation, and target naming. In panel modes, control the cover and light and optionally take dark frames at the exposure times used for the flats. Bind the standalone Trained Sky Flats view to the active profile and refresh on profile change. [Wizard](../../../NINA/ViewModel/FlatWizard/FlatWizardVM.cs) · [App registration](../../../NINA/Utility/IoCBindings.cs) · [MEF composition](../../../NINA.Plugin/PluginLoader.cs)

For the new sequencer item, implement export metadata, factory creation, validation, cloning, reset, serialized configuration and per-filter progress, and a compiled WPF template. Clean up subscriptions on detachment. On retry within the same twilight, revalidate equipment, recompute eligibility, and resume outstanding counts. Surface an exhausted window as a partial result with a warning and the per-filter totals. Propagate cancellation and equipment faults through normal sequencer handling. Add user-facing strings to the source locale. [Sequencer contracts](../../ARCHITECTURE.md) · [Flat-device templates](Datatemplates.xaml) · [Source locale](../../../NINA.Core/Locale/Locale.resx)

### 7. Update the observing guides in `nina.docs`

Maintain the observer documentation in the separate `nina.docs` checkout on `daleg/skyflat-orchestration`, the branch shared by name with the application checkout. Keep the existing Sky Flats sections and their incoming links. The documentation changes belong in the companion repository’s own diff and PR.

- **Flat Wizard** (`docs/tabs/flatwizard.md`). Walk through selecting Dusk or Dawn, arming the session, setting solar-altitude limits and the antisolar pointing altitude, and selecting filters and optional type hints. Cite the observing strategies behind the chosen field and the exposure estimates. Use a worked example to explain why the engine may wait, switch filters, or finish with a partial count. Explain how to read per-filter estimates and uncertain window edges in the standalone **Trained Sky Flats** view.
- **Equipment** (`docs/tabs/equipment/filterwheel.md`). Show the historical table and explain how its measured boundaries differ from the Wizard’s forecast.
- **Advanced Sequencer** (`docs/sequencer/advanced/instructions.md`). Document **Twilight Sky Flats Session** alongside the existing single-filter instruction. Cover setup, mount and enclosure prerequisites for automatic pointing, progress, retry and partial completion. Link to the Wizard’s shared guidance on filter choice, window detection, and training.
- **Release verification.** Mark the new workflows as planned while development is underway. Once both entry points are verified, walk through both guides against the implementation, check labels and defaults, update screenshots from the compiled views where needed, and remove the preview notices. Build the documentation with MkDocs and check links, section anchors and example results before publishing with the corresponding application release.

## Verification and release

| Layer | Acceptance evidence |
| --- | --- |
| Astrometry and window logic | Compare solar altitude and azimuth with documented reference values. Test 0° geometric altitude, azimuth wrap, rising/falling branches, local midnight and DST, late entry, disjoint filter windows, and high-latitude partial or absent crossings with a fake clock. |
| Mount and enclosure | Simulate native Alt/Az and equatorial-only mounts, tracking and dithering, a parked or disconnected mount, false slew results, misaligned or closed dome, and cancellation during slew or settle. Assert command ordering and zero captures while motion or required synchronization is outstanding. |
| Scheduler and training | Simulate complete dusk and dawn runs with arbitrary filter names, same-type filters of different throughput, unknown types, no wheel, wheel delays, clipped probes, transient cloud, and unattainable quotas. Verify boundary brackets, unknown edges, training isolation, and partial-result reasons. |
| Integration and compatibility | Feed an identical simulated twilight through both entry points. Compare filter decisions, saved-frame counts, metadata and training records. Exercise pause/retry/reset, save failure, profile changes, legacy sequence JSON, MEF discovery, and compiled Wizard and sequencer templates in STA tests. |
| Observing validation | Compare fixed-order and automatic runs on recorded twilight data, then validate on real dusk and dawn sessions. Record saved flats per requested filter, target-ADU error, predicted versus observed window edges, and time lost to probing, switching, and settling. Use these results to tune proposed defaults and verify the examples in both observing guides. |

Use the [repository testing map](../../../.agents/skills/nina-repository/references/testing-map.md) to select focused fixtures at each stage. The first implementation slice should end with one filter, simulated twilight, and verified motion and save sequencing. Multi-filter scheduling and persistence can then be evaluated against that baseline before either UI offers automatic operation.
