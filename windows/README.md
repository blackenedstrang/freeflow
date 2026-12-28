# FreeFlow for Windows

A native Windows 10/11 port of FreeFlow, built on .NET 10 (WinForms). It runs from
the notification area (system tray): hold a shortcut, speak, release, and the cleaned-up
text is pasted where your cursor is.

The macOS app (`../Sources`) is unchanged. This port reuses its behaviour, prompts and
provider protocol. The platform-independent logic was ported to C# in `src/FreeFlow.Core`.

## Install and run

1. Get `FreeFlow.exe`:
   - **Released build (recommended, updates itself):** download `FreeFlow-windows-x64.exe` from the newest `windows-v…`
     entry on the [releases page](https://github.com/blackenedstrang/freeflow/releases).
   - **From CI (doesn't update itself):** open the latest successful **Windows** workflow run in GitHub Actions and
     download the `FreeFlow-windows-x64` artifact (`FreeFlow-windows-arm64` for ARM PCs).
   - **Build it yourself** (any OS with the .NET 10 SDK):
     ```bash
     dotnet publish windows/src/FreeFlow.Windows -c Release -r win-x64 -o windows/artifacts/win-x64
     ```
2. Put `FreeFlow.exe` somewhere permanent, e.g. `%LOCALAPPDATA%\Programs\FreeFlow\`. It is
   self-contained, so no .NET runtime needs to be installed.
3. Run it. The exe is unsigned, so Windows SmartScreen may warn you: choose
   **More info → Run anyway**.
4. The setup window asks for an API key. Groq's free tier works
   ([console.groq.com/keys](https://console.groq.com/keys)), as does any OpenAI-compatible endpoint.
5. If recording fails, open **Settings › Privacy › Microphone** in Windows and turn on
   *Let desktop apps access your microphone*.

## Using it

| Action | Default |
| --- | --- |
| Hold to talk | **Right Ctrl** (hold, speak, release) |
| Tap to toggle | **Right Ctrl + Shift** (press once to start, again to stop) |
| Cancel a toggle recording or a transcription | **Esc** |
| Paste the last transcript again | Disabled. Set it in Settings › Shortcuts, or use the tray menu |

To change any shortcut, open Settings › Shortcuts. You can pick a preset (Right Ctrl,
Right Alt, F8) or record any key combination. A modifier on its own can be a shortcut.

Left-click the tray icon to open Settings. Right-click it for the menu: Start/Stop,
Paste Last Transcript, Run Log, Paste Custom Word to Vocabulary, Microphone, Launch at
Login, Re-run Setup, Check for Updates and Quit.

## Feature parity with macOS

| macOS feature | Windows |
| --- | --- |
| Hold / toggle / double-tap shortcuts, start delay, exact modifier matching | ✅ Same shortcut engine, using Windows virtual-key codes |
| Groq/OpenAI-compatible transcription (whisper `verbose_json`, hallucination filter) | ✅ |
| LLM cleanup with fallback model, rate-limit cooldowns, temperature fallback | ✅ |
| Custom system/context prompts, vocabulary, dictation and output language | ✅ |
| Preserve exact wording (globally or per shortcut), verbatim translation | ✅ |
| "Press enter" voice command, voice macros | ✅ |
| Context capture (app, window title, selected text, active-window screenshot → summary) | ✅ Uses UI Automation and screen capture |
| Edit Mode (transform selected text, automatic or with a modifier) | ✅ Reads the selection via UI Automation. Some apps don't expose it |
| Paste into the original field after switching windows | ✅ Opt-in. Refocuses the original window, or tells you to use Paste Again |
| Clipboard preserved and restored after pasting | ✅ Text, images, files and rich text (memory-backed formats up to 64 MB) |
| Keep dictations out of clipboard managers | ✅ Excluded from Win+V history and cloud clipboard |
| Realtime streaming transcription | ✅ Falls back to file transcription |
| Backup providers when the main provider is rate limited | ✅ Windows only for now (see below). Not in the macOS app |
| Mute other audio while dictating | ✅ |
| Recording overlay with level meter, Hold/Tap badge, timer, stop button | ✅ Never takes focus and is excluded from screenshots |
| Run log with retry/delete/clear (last 20) | ✅ |
| Microphone selection, sounds and volume, launch at login | ✅ |
| Updates | ✅ Checks GitHub, notifies you and installs with one click (see "Updates" below) |
| Fn key presets | ➖ Software can't see Fn on Windows. Right Ctrl / Right Alt / F8 replace it |

## Backup providers

In **Settings › Backup Providers**, add one or more providers that FreeFlow uses when your main provider answers
"rate limit / quota exceeded" (HTTP 429):

- FreeFlow tries the entries in order and goes back to the main provider when its limit resets.
- Transcription, cleanup and context each fail over on their own.
- **Add ▾** has starting templates for Mistral, OpenAI, Together AI, DeepInfra and a local Speaches server. Check the model names on the provider's site.
- When a backup is used, the overlay shows a short blue note, and the Run Log records which provider handled each step.
- Errors from the main provider other than rate limits (wrong key, server errors) are not failed over; you should see them. Once the main provider is rate limited, a broken backup is skipped and the next one is tried.
- A rate-limited provider is skipped for at most 15 minutes, so the main provider is tried again soon after its limit resets or your plan changes.
- Local servers (localhost) don't need an API key.
- Each entry must be a **different service**. FreeFlow refuses a second entry for the main provider, or two entries for one provider, both in Settings and in Setup, and skips any such entry at run time. Using several accounts or keys of one provider to get around its rate limits breaks most providers' terms (Groq's Acceptable Use Policy forbids it), and keys in one organization share the same limit anyway.
- Privacy: a backup receives the same data the main provider would have received: audio, transcript, and app context if context capture is on. Its own terms and data policy apply. Backup keys are encrypted with DPAPI like the main key.

See [issue #2](https://github.com/blackenedstrang/freeflow/issues/2) for suggested providers.

## Updates

Release builds look for a new version 30 seconds after start and then every 4 hours. You can change the interval or
turn this off in **Settings › General › Updates**. **Check for Updates…** in the tray menu checks right away.

- When a new version exists, a notification appears and the tray menu shows **Update to …**. The update window lists
  what changed and offers **Install now**, **Later** and **Skip this version**. Nothing is installed until you choose to.
- FreeFlow waits for a running dictation to finish, then restarts as the new version. Settings, keys and the run log stay.
- The new version must start successfully, or the previous one is restored automatically.
- Every update is signed. FreeFlow checks the signature, version and file hash, refuses older versions, and downloads
  only from GitHub over HTTPS. The check sends no personal data.
- `FreeFlow.exe` must be in a folder you can write to, such as `%LOCALAPPDATA%\Programs\FreeFlow\`.
- Builds from CI artifacts or your own PC don't update themselves. Install a build from the
  [releases page](https://github.com/blackenedstrang/freeflow/releases) once; from then on it updates itself.

### Publishing updates (maintainers)

`.github/workflows/windows-release.yml` publishes each Windows change merged to `main` as release
`windows-v0.1.<run number>`. It needs a signing key, which you create once:

```powershell
$p = New-Object System.Security.Cryptography.CngKeyCreationParameters
$p.ExportPolicy = "AllowPlaintextExport"
$k = [System.Security.Cryptography.CngKey]::Create([System.Security.Cryptography.CngAlgorithm]::ECDsaP256, $null, $p)
$b = [Convert]::ToBase64String($k.Export([System.Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob), "InsertLineBreaks")
"-----BEGIN PRIVATE KEY-----", $b, "-----END PRIVATE KEY-----" | Set-Content -Encoding Ascii "$HOME\windows-update-key.pem"
```

This works in every Windows PowerShell version. `Get-Content "$HOME\windows-update-key.pem" -Raw | Set-Clipboard` copies it.

1. In the repository's **Settings › Environments**, create `windows-release` and limit its deployment branches to `main`.
2. Add an environment secret `WINDOWS_UPDATE_SIGNING_KEY` with the whole contents of the file.
3. Keep a safe offline copy of the file and delete it from your PC.

Whoever has this key and can publish releases here can update every installed copy. If it is lost or replaced,
installed copies refuse further updates, and a build signed with the new key has to be installed by hand once.

## Privacy and security

- **Credentials** live in `%APPDATA%\FreeFlow\secrets.dat`, encrypted with Windows DPAPI for
  your user account. They never go into `settings.json`, logs or error messages.
- **Run log and audio** (`history.dat`, `audio\*.wav.dat`) are also DPAPI-encrypted and capped
  at 20 runs. Clear them any time from Settings › Run Log.
- **No telemetry, crash reporting or log files.** Network traffic goes only to the provider URLs
  you configure. The HTTP client sends no cookies and refuses redirects, so the API key is never
  forwarded to another host.
- **Context capture** sends the active app name, window title, selected text and an active-window
  screenshot to your context model. FreeFlow's own windows are skipped. Turn this off in Settings ›
  Context to send only audio and transcript text.
  - The screenshot is taken from the screen pixels in the active window's area. Anything shown on
    top of that window at that moment, such as a popup or a notification, can appear in it.
  - If the active window can't be captured, FreeFlow captures the whole desktop instead. This is on
    by default, as on macOS. Turn off *Fall back to a full-desktop screenshot* in Settings ›
    Context if you never want the full desktop sent.
- **Keyboard hook:** FreeFlow uses a standard low-level keyboard hook to see shortcuts. It never
  records keystrokes. It only ever blocks a non-modifier key that is one of your shortcuts, and
  Ctrl/Alt/Shift/Win always pass through.
- **No admin rights.** FreeFlow runs as you (`asInvoker`). Launch at login uses the per-user
  `HKCU\…\Run` key.
- **Limitation:** like every non-elevated app, FreeFlow can't paste into windows running as
  administrator (UIPI), or into the lock screen or UAC prompts.

## Development

```bash
cd windows
dotnet build FreeFlow.slnx                         # builds everything (works on Linux/macOS too)
dotnet run --project tests/FreeFlow.Core.Tests     # dependency-free test runner
```

- `src/FreeFlow.Core`: platform-independent logic, ported from the Swift sources. It covers
  shortcut matching and the session state machine, provider clients, prompt construction,
  transcript sanitizing, settings, and history.
- `src/FreeFlow.Windows`: the Win32/WinForms layer. This includes the keyboard hook, waveIn
  capture, clipboard, SendInput, UI Automation, screen capture, overlay, tray and settings UI.
- `tests/FreeFlow.Core.Tests`: tests ported from `../Tests`. They use synthetic fixtures and a
  fake provider transport, and never call live providers.
- `tests/FreeFlow.E2E`: end-to-end test that CI runs on a real Windows desktop. It starts the
  published exe against a local fake provider with synthetic audio, dictates into Notepad with
  simulated key presses, and checks the paste, clipboard restore, Esc cancel, single instance and
  encrypted storage. It uses a test mode that is active only when `FREEFLOW_E2E=1` is set. In that
  mode, `FREEFLOW_DATA_DIR` replaces `%APPDATA%\FreeFlow` and `FREEFLOW_TEST_AUDIO` (a WAV file)
  replaces the microphone.
- No NuGet dependencies.

### Manual test checklist (required on a real Windows PC)

Unit tests cover the core logic. The parts that touch the OS can only be verified by hand:

- [ ] Hold Right Ctrl → overlay and start sound → speak → release → text is pasted in Notepad, a browser, and Word/Office.
- [ ] Right Ctrl + Shift toggle; Esc cancels; the overlay stop button stops.
- [ ] Double-tap to toggle (when enabled); start delay.
- [ ] Clipboard content (text and an image) is restored about 1 s after the paste. Dictation is absent from Win+V history by default.
- [ ] "…press enter" sends Enter after pasting.
- [ ] Edit Mode: select text in Notepad, hold the shortcut and say "make this formal". The selection is replaced.
- [ ] Context capture: Run Log shows the app and window title, and the screenshot status is "available". The overlay is not in the screenshot.
- [ ] Original-field insertion: start dictating in Notepad, switch windows while it transcribes. The text lands in Notepad.
- [ ] Microphone switching; unplugging the mic shows a clear error; with microphone privacy blocked you get the privacy hint.
- [ ] Locking the PC (Win+L) mid-recording leaves no stuck shortcut.
- [ ] Launch at login; a second instance shows the "already running" message.
- [ ] Per-monitor DPI: the overlay and settings look right at 100% / 150% / 200% scaling.
