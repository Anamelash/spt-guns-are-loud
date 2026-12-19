> Current archive installation uses the included BepInEx preloader and compiled DSP, without game-file patches. The loader requires the exact supported UnityPlayer hash verified with SPT 4.1.7. Metadata registration instructions below describe the legacy development workflow only.

# Headphone mixer generator

Use Unity 2022.3.43f1. Create a minimal project in a folder of your own outside
the repository (the scripts take it as `-MixerProject`, or from the
`GAL_MIXER_PROJECT` environment variable), copy the verified
original mixer to `Assets/Validation/VanillaMasterMixer.mixer`, and copy
`MixerRouteGenerator.cs`, `GunshotContrastMixerRouteTable.cs`,
`GunshotContrastMixerRouter.cs`, `MixerContrastRuntimeValidation.cs` and
`MixerOfflineValidation.cs` to `Assets/Editor`.
The generator makes fresh baseline/candidate copies from that immutable input.
Both the game's Meta XR reflection plugin and the reviewed GAL audio plugin
must be preloaded in the Editor before opening this project.

Run:

```powershell
& 'C:\Program Files\Unity\Hub\Editor\2022.3.43f1\Editor\Unity.exe' `
  -batchmode -quit `
  -projectPath 'D:\Games\SPT mods\spt-guns-are-loud\docs\internal\headphone-model-2026-09-07\mixer-project' `
  -executeMethod GAL.HeadphoneMixerGenerator.Build `
  -logFile 'D:\Games\SPT mods\spt-guns-are-loud\docs\internal\headphone-model-2026-09-07\mixer-project.log'
```

The generator wraps every dry child of `World` except `Headphones` in a
`GAL Passive` bus. Its nine ParamEQ effects are neutral in every original
snapshot. The stock headphone subtree remains intact. Twelve new parallel sends
feed one `GAL Electronics` receive and one persistent native processor. Nine
routes follow the existing Guns, player, NPC, environment, ambient and
effects-return category sends. At runtime those nine GAL sends inherit the
active EFT headset's matching send levels; this preserves category balance and
hard mutes while replacing only the processor. Three direct routes cover
NonspatialBypass, Voip and Occlusion. In Vanilla, the new sends and electronic
bus are silent, and the passive bus is neutral.

The generator also adds one neutral `GAL Contrast Input` child to each of the
52 explicitly mapped direct-source groups. Moving a source to that child applies
one shared contrast level before the original parent effects and sends. Guns,
grenades, VOIP, UI, music, shared returns and unknown routes are not inferred
from the hierarchy and remain on their original groups.

The native effect exposes its seven ABI 2 colouring controls as
`GAL_ElectronicsLowShelfDb`, `GAL_ElectronicsLowShelfHz`,
`GAL_ElectronicsPresenceDb`, `GAL_ElectronicsPresenceHz`,
`GAL_ElectronicsNoiseDb`, `GAL_ElectronicsSaturation` and
`GAL_ElectronicsDelayMs`, and its ABI 3 band order as
`GAL_ElectronicsBandOrder`, all neutral in every snapshot. The Editor must have
preloaded the current `GalHeadphoneElectronics.dll` (copy it to
`Assets/Plugins/x86_64`): the generator refuses an effect definition with
other than 20 parameters, which an older DLL would give.

The generated bundle is a prototype until the offline renderer confirms that
Vanilla is identical and the fitted passive curve meets its error bound.

## Variant for Sound Engine Backport

Sound Engine Backport (SEB) replaces the master mixer with its own live mixer
(`live_mastermixer.bundle`). The client installs a second variant built on that
mixer into SEB's loader slot, so SEB makes it the master. The client accepts it
only for the SEB bundle whose SHA-256 is `SebIds.SupportedLiveBundleSha256`;
any other SEB mixer keeps Vanilla headphones.

Export SEB's bundle to an editor mixer with AssetRipper (Export → Unity project)
and copy `Assets/Resources/Audio/MasterMixer.mixer` (without its `.meta`) to
`Assets/Validation/LiveMasterMixer.mixer`. Copy the current
`GunshotContrastMixerRouteTable.cs` with the generator, then run:

```powershell
& 'C:\Program Files\Unity\Hub\Editor\2022.3.43f1\Editor\Unity.exe' `
  -batchmode -quit -nographics `
  -projectPath '<mixer-project>' `
  -executeMethod GAL.HeadphoneMixerGenerator.BuildLive `
  -logFile '<log>'
```

It writes `bundle-live/gal_headphone_mixer_live` and the `live-*.txt`
manifests. The live mixer calls `NonspatialBypass` `Bypass`; the same exposed
name `GAL_ElectronicsNonspatialBypassSend` feeds the electronics from it. Its
contrast table is the stock one plus `AmbientInRoomTone`,
`AmbCutsceneCommonEffects`, `SFXBypass/AmbFirefight` and `Guns/Impacts`.
SEB's bypassed Meta XR reflection and World highpass are left as they are.

Validate before embedding:

```powershell
uv run --with UnityPy python build/headphones/verify_compiled_mixer.py `
  <seb-live-mixer.json> <bundle-live/gal_headphone_mixer_live> `
  <live-gunshot-contrast-routes.txt> Bypass 56
./build/headphones/validate-native.ps1 -Variant Live -Profile sordin -Snapshot Outdoor
```

`seb-live-mixer.json` is the `AudioMixerController` typetree of SEB's bundle
dumped with UnityPy. The live render's baseline is SEB's own compiled bundle.
Then copy the bundle to `client/GunsAreLoud.Client/Assets/gal_headphone_mixer_live`.
`headphone-mixer-live-contract.txt` lists the 132 exposed parameters and three
snapshots of SEB's mixer.

`validate-native.ps1 -Profile <sordin|comtac2|cens> -Snapshot <Outdoor|Indoor|Bunker> -Tag <name>`
also checks the colouring controls. `-PreviousBundle` names the bundle built
before the current one (default: the local v1 backup); with every control at
its default the Realistic render must match it within -90 dBFS. Self-noise is
calibrated at the electronics bus against white noise of known level sent
through the `NonspatialBypass` route with `Wet=0`, because the stock World,
InGame and Master effects treat noise, tones and clipped waves differently.
The voicing sweep compares the measured change with the RBJ design at eight
frequencies, band order 2 must match its Butterworth design against the
first-order edges at five frequencies, and the output stage must stay
monotonic and under the level the hard clamp reaches for the same input. `-Tag` keeps a new report beside the
earlier ones.

The native renderer loads compiled bundles rather than Editor mixer controllers,
whose exposed-name lookup differs from the game's hash lookup.
`verify_compiled_mixer.py` compares stock groups, effects, sends, exposed
parameters and all snapshot values to the current game's compiled constants
by GUID. It permits the documented passive reparenting and inserted nodes in
the serialized effect list; it does not excuse changes to stock send targets.
Pass the generated `gunshot-contrast-routes.txt` as the third argument so it can
also verify every compiled input parent, neutral fader and route count.

Native Unity 2022.3 calibration is essential. ParamEQ `Frequency gain` is the
biquad amplitude coefficient `A = 10^(gainDb / 40)`, so a control value of 2
produces approximately +12.0412 dB at the band center. The parameter labelled
`Octave range` behaves as inverse Q (`1 / Q`), not as a bandwidth measured in
octaves. Native spectral, shared-detector and Vanilla-equivalence checks remain
required before embedding or installing a candidate bundle.

## Legacy install-time registration

Unity 2022.3 has no managed runtime API for registering a new native mixer
effect. `install-native-plugin.ps1` can register the pinned
`GalHeadphoneElectronics.dll` in the exact supported isolated installation's
serialized `BuildSettings.preloadedPlugins` before the player starts. The current release does not run this installer: its BepInEx preloader registers the native effect in memory instead.

The default is a read-only dry run:

```powershell
./build/headphones/install-native-plugin.ps1
```

`-Apply` is permitted only when the pinned DLL hash matches and the game is
closed. It backs up the original metadata and DLL state, verifies that only
BuildSettings object 11 changes, reloads the serialized output, and atomically
replaces the file.
`-Restore` requires exact installed hashes and restores only that backup. The
tool never closes the game or edits the Guns Are Loud configuration.
