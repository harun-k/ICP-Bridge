# ICP Bridge

<img src="docs/icon.png" width="96" align="right" alt="ICP Bridge icon">

ICP Bridge puts your aircraft's radios, fuel and engines on the screen of the WinWing ICP in DCS World,
in aircraft other than the F-16. You tune the radios from the ICP's keypad, and the other buttons can show
extra pages, run a stopwatch or timer, or work switches in the cockpit.

It does not touch the DCS install folder, so it does not fail the integrity check. Everything it adds
goes in `Saved Games`. In the F-16C it does nothing: SimAppPro draws the real DED there, as always.

![The ICP screens](docs/screens.png)

## What you need

- A WinWing ICP ("WINCTRL ViperAce ICP").
- DCS World.
- Windows 10 or 11. Nothing else has to be installed.
- SimAppPro, for the F-16's own lettering. Without it the screen uses a built-in dot-matrix font.

## Setting it up

1. Download the zip from the [Releases](../../releases) page and unpack it anywhere you like.
2. Start `IcpBridge.exe`. It sits in the tray, next to the clock, and its window opens the first time.
3. On the **Setup** tab choose your DCS folder and press **Install**.
4. Tick **Start ICP Bridge with Windows** if you want it running every time.
5. Start a mission. The screen appears a moment after you are in the cockpit.

The Setup tab also lists any ICP buttons that you have bound in DCS and that ICP Bridge uses too. Clear
those in DCS (Options, Controls), or one press will do two things.

![The Status tab](docs/window-status.png)

## The screen

```
COM1 305.000    23:46:23      radio 1, mission clock
COM2 127.500     T 00:01      radio 2, stopwatch

FUEL 10570     TIME 1+46      fuel, time left at the present burn
RPM 87 88    EGT 665 670      engines
```

## Tuning the radios

Press COM1 or COM2, type the frequency on the keypad and press ENTR. RCL takes a digit back and RTN leaves.
LIST shows your saved frequencies; press the number of one to tune it. Saved frequencies are entered on
the **Frequencies** tab.

## The other buttons

Every button except COM1, COM2 and the keypad does what you choose on the **Buttons** tab.

![The Buttons tab](docs/window-buttons.png)

As installed:

| Button | What it does |
| --- | --- |
| IFF | Puts the radio you changed last back on its earlier frequency. |
| A-A | Stopwatch: start, stop, clear. |
| A-G | Your position (with MGRS in helicopters). Press again to set a mark, then it shows bearing and distance to it. |
| WX | Wind at your position. |
| SEQ, RTN | Wake the screen if it has gone blank. |

LIST, the INC/DEC rocker, the four-way switch, DRIFT C/O and WARN RESET are free. Any of them, and the
ones above, can be given one of these:

- Radio back to its earlier frequency
- Guard on radio 1 or 2 (243.000 or 121.500); press again to return
- Next or previous saved frequency on radio 1 or 2
- Stopwatch
- Countdown timer (type minutes and seconds, ENTR starts it; it flashes at zero)
- Position and mark
- Page: wind
- Page: engines (fuel flow and the other engine numbers)
- Page: flight (speed, heading, altitude, height above ground, climb, G, angle of attack)
- Page: fuel (total, time left, flow, internal and external)
- Page: warnings (the AH-64's warning, caution and advisory list)
- Wake a blank screen
- Nothing, which leaves the button free for a DCS binding

A page stays on the screen until its button is pressed again. Bearings and wind are magnetic.

### Cockpit controls

A button can also work any switch or key of one aircraft. On the **Buttons** tab press **Add...**, choose
the button and the aircraft, and pick the control from that aircraft's own list (the names are the ones in
DCS's control options). The script works the control, so nothing is bound in DCS. In that aircraft the
button then does this instead of its usual function; in every other aircraft it is unchanged.

The lists are read from the DCS folder; nothing is written there. General simulator commands that DCS
keeps inside the game (most controls of the older and Flaming Cliffs aircraft) are not in the lists.

## Threat alerts

When the aircraft's radar warning receiver reports a radar locked on, **RADAR LOCK** blinks on the screen.
When it reports a radar guiding a missile, the screen shows only **MISSILE LAUNCH** in large letters,
blinking, until the signal stops.

![The Alerts tab](docs/window-alerts.png)

- The information is what DCS hands out for the receiver. Heat-seeking missiles give no radar signal and
  are not seen, and a server that switches sensor export off gives no alerts.
- Only the letters light up. The screen is never lit as a whole, which this display does not take well.
- On the **Alerts** tab the alerts can be switched off, each can be given its own blink pattern, and
  **Show me on the ICP** plays both without DCS.

## The lettering

The **Text** tab sets how the letters sit on the screen. The standard is the F-16's own letters, 24 to a
line. **Exactly as the F-16** puts every dot where SimAppPro puts it in the F-16.

![The Text tab](docs/window-text.png)

## Aircraft

| Aircraft | Radios | Fuel |
| --- | --- | --- |
| F/A-18C | COM1, COM2 | pounds, from the IFEI |
| AH-64D | UHF, VHF | pounds, from the up-front display |
| CH-47F | UHF, VHF | pounds |
| C-130J | UHF1, VHF1 (typed into the pilot's CNI for you) | pounds |
| anything else | none | percent |

## How far it has been tested

- Flown: the main screen and tuning in the F/A-18C and CH-47F, and the main screen in the AH-64D and C-130J.
- Built and tried on the ICP, but not yet flown: tuning in the C-130J, the extra pages, cockpit controls
  and the threat alerts. Whether DCS hands out radar warnings in a given aircraft is not known yet.

If something does not work in your aircraft, open an issue and attach `IcpBridge.log` and the dump of that
aircraft (both buttons are on the Status tab).

## Good to know

- ICP Bridge has to be running while you fly.
- A server that switches exports off leaves the screen blank.
- SimAppPro keeps asking DCS for the F-16's DED in other aircraft once you have flown the F-16, and
  would draw an empty screen over this one. ICP Bridge's script leaves that one request unanswered
  outside the F-16. Nothing in SimAppPro is changed.
- To remove it: **Remove** on the Setup tab, untick the start-with-Windows box, delete the folder.

## Building it yourself

Run `build.ps1`. It uses the C# compiler that ships with Windows; no SDK is needed. The result is
`app\IcpBridge.exe`.

`tools` holds what was used to test it without flying: `fake-dcs.ps1` feeds the app a pretend Hornet,
`threat-demo.ps1` plays the alerts, `harness.lua` runs the export script outside DCS, and
`make-icon.ps1` draws the icon.

## Credits

The ICP's display protocol was worked out by the MIT-licensed projects
DedSharp by Byron Roosa and winctrl-icp-info by paladin2005.

ICP Bridge is not made or endorsed by WinWing or Eagle Dynamics.

## Licence

MIT. See `LICENSE`.
