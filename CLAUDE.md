# StayDown

Windows tray app that keeps chosen apps minimized (never closed) for a set time or on a weekly schedule. Built first for the author's own daily use, with a public release at staydown.app as a later possibility. The repo is public and people will read it as an example of the author's work, so keep code and docs presentable. Judge changes by the author's own use first, but don't hard-code anything specific to one PC or person. Personal details stay out of this repo.

## Design rules
- Starting a block is easy; weakening one is hard. Ending a running block early, or changing the live schedule or a preset it uses, needs admin. Anything new (settings, quit, updates, imports) must not open a way around that from a standard account.
- Anything a standard account can write or name (HKCU, AppData, `Local\\` names) must never stop the app from starting, or it becomes a way around the blocks. Catch it, log it and carry on.
- Minimize only. Never close or kill a user's apps.
- It must run in the user's own session, because a SYSTEM service can't touch windows on the desktop.
- Voice: short, calm, a little cheeky. Apps are kept "down". Buttons and errors stay literal. Neat and pleasant, not over the top.
- Animations must respect `ClientAreaAnimation` and stop when the window is hidden.

## Build and install
- Build: `dotnet build src -c Release`. Install (admin PowerShell): `install.ps1`, which takes the built exe or a `StayDown.exe` next to it. The user runs the install, since agents have no admin.
- Targets .NET Framework 4.8 because it ships with Windows, so users have no runtime to install. Keep the output a single exe.
- The installer often runs elevated as a different account from the one using the app, so `$env:USERNAME` is wrong there. It uses the owner of `explorer.exe` in the current session.
- The scheduled task starts the app every minute. Quit leaves a volatile registry key, so that relaunch exits unless a block is due.

## Testing
- A dev build shares its data folders and single-instance lock with the installed app, so running it only brings the installed one to the front. To test, build a copy of `src` with the `StayDown` folder, registry and `Local\\` names in `Store.cs`, `Program.cs` and `Win.cs` changed. Point its `Shared` and `Mine` folders at the temp folder, so cleaning up doesn't touch ProgramData or AppData.
- Keep test blocks under a minute, and aim them at a dummy app. A running block can't be killed without admin.
- UI Automation inflates the app's CPU use. Measure CPU without it attached.

## Old data
- The app was called Focus Presets. The installer and `Store.cs` carry over data from the old name.
- Schedule files without a `timeZone` are from before it existed and mean London.
