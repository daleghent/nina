# NINA.Sequencer Architecture

## Purpose

`NINA.Sequencer` contains the advanced sequencing engine: the sequence tree model, runtime execution pipeline, serialization layer, target/template storage, and the expression/symbol infrastructure used by sequence entities.

Build shape from `NINA.Sequencer.csproj`:

- Target framework: `net10.0-windows`
- Output type: `Library`
- WPF enabled
- References `NINA.Sequencer.Generators` as an analyzer/source generator
- Emits compiler-generated files

## Top-Level Structure

- `SequenceItem/`
  Concrete executable items grouped by feature area (`Autofocus`, `Camera`, `FilterWheel`, `Focuser`, `Guider`, `Imaging`, `Platesolving`, `Rotator`, `SafetyMonitor`, `Switch`, `Telescope`, `Utility`, `Dome`, `Connect`, `Expressions`)
- `Container/`
  Sequence containers such as `SequenceRootContainer`, `SequentialContainer`, `ParallelContainer`, `TargetAreaContainer`, `StartAreaContainer`, `EndAreaContainer`
- `Conditions/`
  Loop, altitude, sun/moon, time, and safety-monitor conditions
- `Trigger/`
  Trigger types grouped into areas such as `Autofocus`, `Connect`, `Dome`, `Guider`, `MeridianFlip`, and `Platesolving`
- `Serialization/`
  JSON creation converters and `SequenceJsonConverter`
- `Logic/`
  Expression and symbol infrastructure (`Expression`, `SymbolBroker`, `UserSymbol`, expression controls/converters)
- `View/`
  XAML/data templates for sequence UI surfaces

## Execution Model

The runtime entry point is `Sequencer.cs`:

- `Sequencer.Start(...)` validates the root container, initializes every item/condition/trigger, runs the root container, and then tears the tree down again.
- Validation is recursive and based on the `IValidatable` interface.
- Containers, conditions, and triggers are normal runtime objects, not pure data nodes.

The root node is `Container/SequenceRootContainer.cs`, which adds sequence-wide concerns such as:

- tracking currently running items
- failure events
- reset/clear behavior
- change tracking through `HasChanges`

## Entity Discovery Model

The sequence entity palette is not hard-coded in one place. Instead:

- built-in sequence entities are exported with MEF metadata (`[Export]`, `[ExportMetadata]`)
- `NINA.Plugin.PluginLoader` loads both built-in and plugin-provided entities
- `SequencerFactory` receives the final entity lists and exposes cloneable prototypes for UI/editor use

This is why sequence entities must implement clone behavior and provide metadata consistently.

## Serialization Model

`Serialization/SequenceJsonConverter.cs` is the JSON entry point.

Important characteristics:

- serializes with `TypeNameHandling.All` and `PreserveReferencesHandling.All`
- deserializes through creation converters backed by `ISequencerFactory`
- supports containers, items, conditions, triggers, and date-time providers

The deserialization flow is factory-based, so sequence entities are reconstructed from registered prototypes rather than arbitrary reflection alone.

File loaders use `SequenceJsonConverter.DeserializeFromFile` to avoid retaining a complete UTF-16 copy of the input. For ordinary files, a bounded preflight validates the document and identifies canonical built-in root and target-area containers before any models are created. A second pass over the same open file populates those containers incrementally, keeping individual target subtrees on the existing converter path. New serialized properties on either envelope need corresponding eligibility and compatibility-test updates in `SequenceFileJsonReader`. Noncanonical envelopes use DOM loading; custom `JsonConvert.DefaultSettings` retain the original string-loading behavior. The sequence model is still constructed eagerly; UI virtualization only bounds the realized controls.

Built-in creation converters reuse nested tokens only from internally owned readers and serializers without custom hooks. External readers, custom converters, plugin entity types and plugin upgraders retain detached JSON copies so migrations cannot change caller-owned documents or a parent's retained upgrade context.

Creation converters retain a bounded cache of successfully resolved built-in sequencer type names, including legacy names. Missing and external types remain dynamically resolved, collectible types are not retained and contextual reflection into another load context bypasses the cache. The legacy assembly fallback order is unchanged.

Sequence loading batches built-in container parent notifications while JSON is populated. After population, one root parent refresh establishes context and a final root validation resolves forward references. During that refresh, the base container omits its redundant per-child validation pass; concrete item callbacks keep their existing behavior. Core watchdog starts wait until final validation. Ordinary attachment, cloning, editor commands and explicit validation remain eager. Custom serializer hooks, external entity population and plugin upgraders keep their original eager callbacks. No plugin API or concrete item callback needs a lifecycle migration.

Target-coordinate instructions and altitude conditions own their effective coordinate values. Attachment establishes inheritance before publishing coordinate or angle notifications, then copies the nearest target's values. Local RA/Dec definitions remain dormant during inheritance and their errors do not block execution; offsets and rotation retain their normal validation. Both synchronization directions suspend writes during protected updates and instance-local JSON hydration. Successful standalone expression values replace one signed axis on a coordinate clone, preserving the other axis, epoch and clock. Instructions reset coordinates on detach while conditions retain their last position.

Coordinate hydration snapshots both legacy axes before migrating empty definitions. Explicit standalone definitions, including zero and formulas, take precedence. `WaitForAltitude` and `WaitUntilAboveHorizon` explicitly select legacy `Data.Coordinates` and bind it to their owned input for construction, cloning and validation. Other coordinate instructions use their base `Coordinates`; the base class does not adopt a plugin's `Data` coordinates implicitly. The final parent refresh restores inherited values before the completed graph is validated.

Dirty-tracking property metadata is shared by runtime type and property name. Root lookup and named change-set evaluation remain per notification; the cache must never retain entity instances or cache their dirty state.

## Hub Switch Targets

`SetSwitchValue` retains legacy `SwitchIndex` data and optional `HubDeviceId` and `HubChannelId` fields. An index-only item captures device and native channel identity when it first resolves against a real composite or ordinary driver channel. Existing serialized field names remain unchanged. Once either identity field is present, validation and execution require one writable matching channel. Internal selection refresh, cloning and disconnect preserve identity. Writes prefer `ISwitchMediator.SetSwitchValueByIdentity`. The obsolete index API is used only when identity metadata is absent or the implementation reports unavailable identity support through `NotSupportedException`. Before that fallback, execution checks cancellation and resolves the saved identity again against current connected equipment, updating its numeric position. Missing, ambiguous or read-only targets and operational failures do not trigger a positional write.

## Target And Template Storage

Two controllers manage user-authored sequence assets:

- `TargetController`
  Watches the target folder from `ISequenceSettings.SequencerTargetsFolder`, loads `.json` target containers, and can add/delete targets.
- `TemplateController`
  Loads built-in templates from `NINA/Sequencer/Examples` and user templates from `ISequenceSettings.SequencerTemplatesFolder`, storing them as `.template.json`.

Both controllers use `SequenceJsonConverter` and `FileSystemWatcher`, so folder layout and file naming are part of the runtime contract.

`LinkedTemplateContainer` reserves its subtree before resolving or executing it. An existing editor delays execution; new editors cannot open during the reservation. Save and Cancel finish persistence/restoration and editor-history cleanup before waking execution. Parent editors cannot close while descendant editors remain open. Startup resolution preserves these subtrees and queued template refreshes recheck whether the sequencer is running.

The wait uses a five-minute monotonic inactivity deadline. Deliberate routed input within the blocking editor resets it, including input in nested editors; focus, pointer movement and background updates do not. Timeout restores saved templates from the innermost open editor outward and warns once. Save has priority once accepted, failed Save restarts the deadline and Stop preserves edits. Restoration failure goes through normal sequencer failure handling without executing unfinished content. Each edit session owns one completion outcome, published after cleanup or on restoration failure. Property notifications only refresh the UI; the countdown is derived from its activity timestamp. The handoff uses the existing structural-edit lock without changing execution strategies or serialized state.

## Expression And Symbol Infrastructure

The `Logic/` area is a distinct subsystem:

- `SymbolBroker` owns symbols and functions
- `SymbolController` and `SymbolFunctionController` expose live views of broker data
- `Expression` and related controls support expression-backed properties on sequence entities

This subsystem is the reason the project consumes the `NINA.Sequencer.Generators` analyzer.

New expression entities should use `[UsesExpressions(GenerateValidation = true)]`. The generator owns the expression list and existing `IValidatable` implementation; optional preparation and domain-validation hooks retain entity-specific rules. Every `[UsesExpressions]` class also receives a private `ValidateOwnExpressions(issues)` helper for its declared expressions. Containers call it from handwritten validation while keeping child validation and its ordering explicit. Read generated scalar properties when executing or checking conditions so live values are evaluated. Proxy attributes synchronize valid values into stored data. Generated-validation entities already bind expression context during creation, replacement and cloning. Attachment/watchdog ordering remains explicit. See [the generator contract](../NINA.Sequencer.Generators/ARCHITECTURE.md) for diagnostics, hooks and the five container exceptions enforced by tests.

NCalc is an internal expression-engine implementation detail. Public and plugin-facing symbol APIs must use NINA-owned contracts such as `ISymbolFunctionArguments`; they must not expose NCalc types. `ISymbolFunctionArguments.Evaluate(int)` intentionally preserves lazy argument evaluation, so conditional functions should evaluate only the branch they select. Keep NCalc version-specific event arguments and parameter access contained in the internal adapter.

Qualified symbols and functions prefer `Provider.Member`; `Provider_Member` remains supported for legacy expressions and plugins. Exact-name lookup still takes precedence. Otherwise the first dot separates provider and member, or the first underscore when no dot exists, preserving each resolver's existing fallback and case behavior. Dotted references allow underscores in both segments, such as `My_Plugin.Sensor_Value`. The public `SymbolBroker.DELIMITER` and event `QualifiedKey` remain underscore-based for compatibility.

`NCalcExpressionAdapter` handles bare dotted names at both expression parsing entry points. It parses temporary identifiers without NCalc's shared cache, then restores the original names in the private expression tree. Expression definitions, references and function callbacks keep the original spelling; NINA still caches the resulting expression instance. Literal text and escaped identifiers are not rewritten.

Releasing an expression's symbol consumers must also discard its cached parameter inputs under the same lock. The next evaluation then resolves symbols in the current scope instead of accepting values from a former scope. Release itself does not evaluate or invoke value-change validators. Single-reference invalidation preserves the other references and their inputs.

Symbols must unregister when an ancestor loses its sequence root and register again when that ancestor returns. Remove empty symbol-cache scopes as well, since the static cache otherwise retains their containers. Replacing a sequence root must detach its items, conditions and triggers so their watchdogs and expression consumers are released. The lifetime tests keep services, live clones and models alive while checking that deleted entities and unloaded editors can be collected.

Cleanup must tolerate repeated parent notifications and symbols whose expression has been cleared. Never-rooted global definitions retain their existing registration behavior, but a removed global must stay unregistered until reattached.

Template and target loaders explicitly release registrations on detached library previews. `ReleaseExpressionConsumers()` also releases a detached symbol's own cache registration, without changing identifiers or removing the graph's children. Root attachment registers the symbols again. Library reload tests keep the controllers and resolver alive while checking collection of the previous graphs. The broker, advanced sequencer view model and sidebar controllers themselves live for the application session.

Sequence and block initialization belong inside their cleanup `try/finally`, including partial initialization failures. Runtime triggers must release external event subscriptions when any ancestor loses its root, even if their immediate parent remains present or has a running status. Initialization and teardown must tolerate repeated calls and root changes without duplicate subscriptions.

InputTarget coordinate subscriptions in deep-sky and linked-template containers use a thread-independent weak listener. Construction, cloning and target replacement can run on library or execution workers, so these subscriptions must not depend on WPF's thread-local weak-event table or synchronously dispatch to the UI. Replacing or clearing a target must remove the old handler while an externally retained target must not keep its former container alive.

## Editor History

`Editing/` owns an in-memory journal for configuration edits, with lifetime managed by `Sequence2VM`. It records field and structural changes through the WPF editor and preserves current runtime inputs during replay. Undo does not reverse equipment actions.

See [editor history architecture](Editing/ARCHITECTURE.md) for capture, ownership, replay, plugin contracts and integration tests. The [plugin integration example](Editing/README.md) and [core editor coverage inventory](Editing/UI-COVERAGE.md) cover extension usage and template coverage.

## Dependency Position

Project references:

- `NINA.Core`
- `NINA.Astrometry`
- `NINA.Equipment`
- `NINA.Image`
- `NINA.PlateSolving`
- `NINA.Profile`
- `NINA.CustomControlLibrary`
- `NINA.WPF.Base`
- `NINA.Sequencer.Generators` as an analyzer

The project is referenced by the main app, the plugin layer, the installer, and tests. It is both a runtime engine and a plugin extension surface.

## Contribution Notes

- New sequence entities should live under the matching `SequenceItem`, `Conditions`, `Trigger`, or `Container` area and must implement cloning, parent attachment, and validation correctly.
- Add MEF export metadata (`Name`, `Description`, `Icon`, `Category`) for anything that should appear in the sequencer UI or plugin loader registries.
- Keep JSON compatibility in mind; serialization depends on the existing converters and prototype factory model.
- If you use expression-backed properties, follow the generator-based pattern already used in this project instead of hand-writing the same boilerplate.
- Generated expression properties release their symbol consumers automatically. A hand-written `Expression` owner must release the previous value when replacing it and override `ReleaseExpressionConsumers()` so detaching its sequence graph releases the current value.


## Twilight sky flats

The Flat Wizard and the exported `TwilightSkyFlatSession` instruction share a `SkyFlatSessionController` through application DI and MEF. The Wizard always uses a timed session with automatic pointing and passes the same pointing policy to its forecast. The sequencer stores its own pointing choice in the instruction. The controller serializes timed sessions, owns the selected twilight occurrence, and counts each accepted frame when its individual disk write completes. A saved instruction carries its occurrence and per-filter counts through a retry. Reset starts a fresh session.

The shared dither strategy counts confirmed saves across all selected filters. A due dither remains pending across a retry until preparation succeeds. A recentering slew satisfies that movement. Automatic mode compares the Sun’s altitude with the threshold at preparation time, after pauses and filter changes. The legacy `Dither` switch maps to Never or Every saved frame.

Automatic pointing can unpark a parked mount before its first slew. The optional shutter prompt runs before unparking so the dome and telescope mediators can enforce the profile's shutter interlocks. A connected safety monitor must report safe conditions before opening, unparking and slewing. Later recentering requires the mount to remain unparked and the shutter open.

With `ParkAfterSession` enabled, the controller retains session ownership until the mount finishes parking. Full and partial results both end a session. A failed attempt only triggers parking when the sequencer has no retries left. Camera and filter wheel disconnects cancel capture, while cancellation by the caller, profile or site changes, and mount, dome or safety interruptions also cancel mount motion. A secondary parking failure must preserve the original acquisition error.

The per-filter identity and optional throughput hint belong to the equipment profile. Automatic ordering is the default for new settings because the hint only affects automatic ordering. The hint ranks Narrowband, Broadband and Luminance / Clear by transmission and orders the first probes. A probe that is too bright at its minimum exposure postpones filters of higher types, and one too dim at its maximum postpones lower types, until the probed filter is retried. Postponement requires matching camera settings and acceptance bounds no wider than the probed filter's. Filters of the same type or without a type are never compared. Training is stored in `FlatWizardSettings.SkyFlats`. The camera, wheel, site, twilight direction, pointing policy and capture settings select matching observations. Geometric solar-altitude crossings are calculated in `NINA.Astrometry.TwilightFlatWindow`. A trained forecast starts probing when the estimate reaches half the minimum exposure at dusk or twice the maximum at dawn, after pyobs (Husser et al. 2022, section 3.3.2), so a window that opens earlier than training predicts is still observed.

Each candidate checks changes in sky signal per second against its recent measurements and the existing exposure fit. A suspected cloud triggers another measurement without a write, dither, training sample or exposure-limit decision. A return to the previous rate or confirmation of a new stable rate resumes normal metering. So does a recheck that continues the trend from the reference to the suspect reading at a plausible twilight slope. The filter's check then uses that trend for the rest of the attempt, so a steady sky cannot be rejected indefinitely before the exposure fit has a slope or when an earlier twilight's slope does not match. The threshold and one-minute comparison interval are heuristics. Until a setup's own twilights give at least three slopes from readings 0.15° apart, or when their median is implausible, the fit, metering corrections and cloud check use the mean of published twilight slopes, about −1.08 in log exposure per degree (Wei et al. 2014, arXiv:1407.8283; Husser et al. 2022, pyobs section 3.3.2). The sky keeps changing while the shutter is open, so a frame's mean follows the sky near mid-exposure (Tyson & Gal 1993, AJ 105, 1206). Each observation records the Sun's geometric altitude at mid-exposure, and the controller evaluates the next exposure at its own midpoint. Observations from earlier builds recorded shutter opening; the difference is the Sun's motion during half an exposure. After a rejected reading, the corrected exposure is carried along the fitted slope to the middle of the next exposure and only then clamped to the exposure limits. Only the signal above the bias pedestal scales with exposure. Each candidate estimates the pedestal from consecutive readings of one filter with the same camera settings, at most a minute apart and at least four times different in expected signal, and uses zero until such a pair exists. The fit, the metering correction and the cloud check subtract it. The controller logs each measurement and the session result, and clears its progress source before releasing session ownership. The Wizard and sequencer retain the result separately.
