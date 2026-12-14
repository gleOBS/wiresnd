# Virtual input (stage 6): status and research

**Status: no WireSnd driver exists, and none was installed.** Nothing in this branch installs or changes drivers or
Windows security settings. Everything here is research for a decision by the owner; points marked *check* were not
verified on Windows.

## What works without a driver today
- **Loopback of a third render device** (`WasapiLoopbackCapture`, or `WasapiMultichannelLoopbackCapture` when that
  device's mix format has more than 2 channels). Apps play to that device; WireSnd captures its mix. It must be a device
  that makes no sound itself (an unused output, or a virtual cable), and it must not be one of the Home Cinema outputs
  (the window refuses that).
- Native 5.1/7.1 reaches WireSnd only if that third device is configured as 5.1/7.1 in Windows and the app really
  renders that many channels. A stereo device gives stereo; the upmixer then makes surround.
- **Process loopback** (`WasapiProcessLoopbackCapture`, Windows 10 2004+) captures one process, or everything except one.
  The audio still plays on the default device too, so it is not a replacement for a silent input. *check*: which
  channel count it delivers for a 5.1 game.

## Options for a real "WireSnd 7.1" device
| Option | Pros | Cons / blockers |
|---|---|---|
| Existing virtual cable (VB-Audio Cable, VoiceMeeter inputs) | already signed, quick to test | third-party; licence and redistribution are theirs; VoiceMeeter only as a temporary test transport (spec §8) |
| Other installed virtual 7.1 endpoints (some apps add one) | may already be on the PC | not ours to rely on; *check* what exists in the format probe |
| Own driver based on Microsoft's SYSVAD sample (WaveRT, kernel mode) | full control: a 7.1 render endpoint + a loopback/capture side for WireSnd | kernel code; must be signed by Microsoft to load with Secure Boot (attestation signing needs an EV code-signing certificate and a Partner Center account); must work with HVCI/Memory Integrity; some kernel anti-cheats are strict about drivers |
| Test-signed own driver | no certificate needed for a lab | needs test-signing mode (turning off protections): **not acceptable on the owner's gaming PC** |

## Recommendation
1. Now: use an unused output or an already installed virtual cable as the source device; test native 5.1 with it.
2. If the result is worth it: build a minimal SYSVAD-based endpoint in a separate repository/branch, with DSP staying
   in user mode (WireSnd), test it only in a VM or a spare PC, and get it attestation-signed before it goes near the
   main PC.
3. Until a signed driver passes a real system test, call the product "functional with a test transport, not fully
   independent" (spec §27).

## Safe install/uninstall (when a signed driver exists)
- Install with `pnputil /add-driver <inf> /install` from an elevated prompt after a restore point.
- Remove with `pnputil /enum-drivers` → `pnputil /delete-driver oemNN.inf /uninstall`, then check Sound settings.
- Never disable Secure Boot, HVCI or driver signature enforcement for it.
