# StayDown

A small Windows app that keeps distracting apps minimized while you work. Open one during a block and it goes straight back down.

<p>
  <img src="docs/home.png" width="270" alt="Home screen with three presets, a two hour timer and a Start button">
  <img src="docs/running.png" width="270" alt="A running block with a countdown and the StayDown character saying: Not now, Discord.">
  <img src="docs/schedule.png" width="270" alt="Weekly schedule with two time slots, day buttons and a time zone setting">
</p>

I made this for myself. I kept drifting into other apps while working, and I wanted them out of the way without closing them and losing what I had open.

You group apps into presets, then start a timer or set a weekly schedule. Starting a block is easy, but ending one early needs an admin sign-in. That gives you time to think better of it, especially if your everyday Windows account isn't an admin.

It's there to stop an impulse. If you're determined to get around it, you will.

## How it works

It's written in C# and WPF, with no third-party libraries, and builds to a single exe of under 200 KB.

- Twice a second, it checks which windows are open and minimizes the blocked ones.
- Blocks and schedules are saved where a standard account can add a block but can't edit or delete one.
- The app runs without admin rights. When a change needs them, a separate elevated copy makes that one change.
- If the app stops, a scheduled task starts it again within a minute.
- If your settings get damaged, it falls back to defaults and still runs the block.

## Try it

You need Windows 10 or 11 and the [.NET SDK](https://dotnet.microsoft.com/download). Build it, then run the installer from an admin PowerShell window in the project folder:

```powershell
dotnet build src -c Release
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Run both again to update, or add `-Uninstall` to the second one to remove it.

## License

© 2026 Dantegro, all rights reserved. Feel free to read the code, but please ask before reusing it.
