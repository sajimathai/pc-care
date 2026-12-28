# PC Care

A small, free Windows tool that shows what is slowing your computer down and lets you fix it yourself, in plain language.

- **Dashboard** – live processor, memory, graphics, disk and network use, and the programs using the most memory
- **My PC** – brand, model, product and serial number, PC name, Windows version, processor and speed, memory, graphics, screen, storage health, battery, network and BIOS, with a Copy all button
- **Startup apps** – switch programs on or off at Windows start (registry Run entries, Startup folders and Store app startup tasks), or start/stop them now
- **Running apps** – close programs politely (they can ask you to save first), or force-close a stuck one
- **Graphics** – graphics card, type (integrated or dedicated), graphics memory, driver age, screen and usage; checks for display driver resets, graphics error snapshots and black-screen restarts; Reset display (Windows + Ctrl + Shift + B), driver update, DirectX test, Device Manager and graphics settings, plus care tips
- **BIOS** – BIOS version, date and age, embedded controller, UEFI mode, Secure Boot and TPM; flags failed Secure Boot firmware updates; safe BIOS-update guidance, System Information, Device security and how to open BIOS settings
- **Audio** – sound hardware, speakers, microphone, audio service and microphone permission; test sound, sound and microphone settings, Fix sound (restarts the audio service), troubleshooters
- **Battery** – charge, time left, health (now vs new capacity), charge cycles; battery report, power settings and care tips
- **Security & AI safety** – antivirus and firewall status, disk encryption, Memory integrity, Smart App Control, UAC, Remote Desktop, remote-control apps scammers use, which apps used the camera and microphone, unusual start-up items; advice on AI voice/video scams, fake tech support, AI-written phishing and safe use of AI chat; links to Windows Security, a website safety check and a data-breach check
- **System** – Windows version, uptime, last update, pending restart, antivirus, disk health and space, program crashes and freezes, blue screens and forced shut-downs; Repair Windows files (SFC + DISM), Check disk, Reliability history
- **Uninstall** – list installed programs and Store apps and open their own uninstaller, with a note on what to keep
- **Network** – internet speed test (only when you press the button)
- **Report & Tips** – an HTML health report and suggestions, including step-by-step help when videos are slow in Chrome (with a warning if Chrome is not using the graphics card)
- **Settings** – optional automatic clean-up: free memory when it gets full, close apps *you* choose after they are unused, start with Windows (quietly near the clock)

PC Care never closes Windows components or security software, and it changes no other program until you click a button or tick a setting. It starts with Windows and frees memory when it gets full; you can switch both off in Settings.

Works on Windows 10 and 11 with the .NET Framework 4.8 that is part of Windows. No administrator rights are needed.

## Download and install

1. Download `PC-Care.zip` from the newest release on the [Releases page](https://github.com/sajimathai/pc-care/releases).
2. Right-click it, choose **Extract All**, then **Extract**.
3. Double-click **PCCare-Setup.exe** in the extracted folder. If an older PC Care (for example the first PowerShell edition) is found, Setup asks whether to remove it; its saved reports and logs are kept.
4. Open **PC Care** from the Start menu or the Desktop icon.

To remove it: **Settings > Apps > Installed apps > PC Care > Uninstall**. Your saved reports stay in `%LOCALAPPDATA%\PC Care`.

## Build it yourself

On any Windows 10/11 PC, in PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This uses the C# compiler that ships with Windows (`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`) and writes `dist\PCCare.exe`, `dist\PCCare-Setup.exe` and `dist\PC-Care.zip`. The same script runs in GitHub Actions for every release.

## Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

- Everything PC Care measures stays on your computer, in `%LOCALAPPDATA%\PC Care`.
- The **Network** speed test runs only when you press **Run speed test**. It downloads test data from `speed.cloudflare.com` and `ash-speed.hetzner.com`, uploads blank test data to `speed.cloudflare.com`, and opens `google.com`, `youtube.com` and `wikipedia.org` to time how quickly they answer. No personal information is sent.
- The **Internet monitor** (off until you switch it on, on its page or in Settings) downloads 25 MB of test data from `speed.cloudflare.com` every 30 minutes (about 1.2 GB a day), pings your router and `8.8.8.8`, and looks up three website names. Results stay in `internet-monitor.csv` on your computer.
- No accounts, adverts, analytics or tracking.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- **Committers and reviewers:** [Saji P. Mathai](https://github.com/sajimathai)
- **Approvers:** [Saji P. Mathai](https://github.com/sajimathai)

Every release is built from this repository by GitHub Actions and signed only after an approver confirms the signing request. Only `PCCare.exe` and `PCCare-Setup.exe` built from this source are signed.

Until SignPath approval is complete, releases are published unsigned and marked as pre-release. Windows SmartScreen or Smart App Control may warn about them; check the download came from this repository's Releases page.

## Licence

MIT – see [LICENSE](LICENSE).
