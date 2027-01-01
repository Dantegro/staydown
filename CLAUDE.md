# StayDown

Windows tray app that keeps chosen apps minimized (never closed) for a set time or on a weekly schedule. Built first for the author's own daily use, with a public release at staydown.app as a later possibility. The repo is public and people will read it as an example of the author's work, so keep code and docs presentable. Judge changes by the author's own use first, but don't hard-code anything specific to one PC or person. Personal details stay out of this repo. It's all rights reserved on purpose, so don't add an open-source license without asking.

## Design rules
- Starting a block is easy; weakening one is hard. Ending a running block early, or changing the live schedule or a preset it uses, needs admin. Anything new (settings, quit, updates, imports) must not open a way around that from a standard account.
- Anything a standard account can write or name (HKCU, AppData, `Local\\` names) must never stop the app from starting, or it becomes a way around the blocks. Catch it, log it and carry on.
- Apps are matched in `Exe.cs` by process name, then the exe's built-in original name, then a file fingerprint. An app with no built-in name is only safe from renaming once its file is known: picked, running or found by `Installed` when added, or caught by a block before. Those fingerprints are saved as `*.known` files in the sessions folder.
- The process guard is on from startup, not just during blocks. Otherwise a copy frozen beforehand would sleep through a scheduled block while relaunches step aside for it.
- Read JSON only through `Store.FromJson`. Its depth limit stops a junk file from crashing the app past any `catch`.
- Aim to beat an impulse from a standard account, not someone writing code against the app, which runs as the same user. Ask before adding another big part to close a gap.
- Extending a timer adds a second file with the same id, and `Rules.Merge` joins them. Joining may only make a block stricter, because the user can add files too.
- Break time is fixed before a block starts. It's paid for in 30-second slices, each an empty `*.break` file written before the slice is used. Never add a record that gives time back: a standard account could write one.
- A preset is a chosen list. Apps that aren't on it are left alone on purpose.
- Minimize only. Never close or kill a user's apps.
- It must run in the user's own session, because a SYSTEM service can't touch windows on the desktop.
- Voice: short, calm, a little cheeky. Apps are kept "down". The buddy gets the jokes; buttons and errors stay literal. Neat and pleasant, not over the top.
- Animations must respect `ClientAreaAnimation` and stop when the window is hidden.

## Known limits
Accepted, so don't report them as new.
- The app runs as the user, so someone willing to write code against it can beat it. The guard covers settings that stop it from starting, not programs that tamper with it once it's running.
- An app with no built-in name can be renamed past a block only if it was typed in by name, wasn't open, had no Start menu shortcut or registered path, and no block has caught it yet. The editor warns when it finds no sign of a typed app.

## Build and install
- Build: `dotnet build src -c Release`. Install (admin PowerShell): `install.ps1`, which takes the built exe or a `StayDown.exe` next to it. The user runs the install, since agents have no admin.
- Targets .NET Framework 4.8 because it ships with Windows, so users have no runtime to install. Keep the output a single exe.
- The installer often runs elevated as a different account from the one using the app, so `$env:USERNAME` is wrong there. It uses the owner of `explorer.exe` in the current session.
- The scheduled task starts the app every minute. Quit leaves a volatile registry key, so that relaunch exits unless a block is due.
- `Guard.cs` runs every minute as SYSTEM, from the `StayDown Guard` task. It starts the app in the user's session during a block and deletes finished session files, which the app has no rights to do. It builds the app's environment itself, because a compatibility setting or `COMPLUS_*` variable in the user's account can stop a .NET app from starting. Keep it tiny, and never let it run or write to anything a standard account controls.

## Testing
- Dev build: `dotnet run --project src`. Debug builds are called "StayDown Dev" (`Store.Dev`), with their own data folders, registry key and lock, so they run beside the installed app. They never ask for admin and "End now" just works. Quit from the tray before rebuilding, or the exe is locked. `Store.Dev` must stay false in Release, because it turns the protections off.
- To build while a dev copy is running, add `-o` with a folder outside the repo. Don't move `obj` as well, or the build picks up the generated files in `src/obj` and fails on duplicate attributes.
- A Release build shares its data and lock with the installed app, so running it only brings that one to the front.
- Keep test blocks under a minute, and aim them at a dummy app. Outside a dev build, a running block can't be killed without admin.
- Killing a dev copy leaves its test block saved, and the next run picks it up. Let it finish or press "End now" before the next test.
- The guard only works as SYSTEM, so a dev build can't test it end to end. Call `Guard.Start` by reflection with your own token to test the launch.
- UI Automation inflates the app's CPU use. Measure CPU without it attached.
- `taskkill` without `/F` only hides the dev window, which is right. Start the exe again to bring it back.
