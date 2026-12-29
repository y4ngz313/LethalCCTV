# LethalCCTV

![About Y4NGZ](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/about-y4ngz.png)

<p align="center"><a href="https://soundcloud.com/y4ngz"><img src="https://img.shields.io/badge/SoundCloud-FF5500?style=for-the-badge&amp;logo=soundcloud&amp;logoColor=white" alt="Y4NGZ on SoundCloud"></a>&nbsp;&nbsp;&nbsp;<a href="https://www.youtube.com/@marylandcollective3007"><img src="https://img.shields.io/badge/YouTube-FF0000?style=for-the-badge&amp;logo=youtube&amp;logoColor=white" alt="Y4NGZ on YouTube"></a>&nbsp;&nbsp;&nbsp;<a href="https://www.instagram.com/officialy4ngz/"><img src="https://img.shields.io/badge/Instagram-E4405F?style=for-the-badge&amp;logo=instagram&amp;logoColor=white" alt="Y4NGZ on Instagram"></a>&nbsp;&nbsp;&nbsp;<a href="https://x.com/TheKiddY4ngz"><img src="https://img.shields.io/badge/X-000000?style=for-the-badge&amp;logo=x&amp;logoColor=white" alt="Y4NGZ on X"></a></p>

I am **Y4NGZ**, an up and coming rapper out of NYC/Detroit. All of my mods are inspired by the music I write. I want to thank all of you in the Lethal Company Modding Community for your kind words and support of all of my music. Without you I would never have been able to accomplish my dream of becoming a full time musician. I will be touring across the global southern hemisphere in Summer 2027. Dates and cities TBA. If there is somewhere you want me to visit please contact me on my [Soundcloud](https://soundcloud.com/y4ngz).

## Generative AI usage

The entire code base of this mod was created with generative AI. Assets are  
free, licensed, paid for, or generated with AI tools. If you do not wish to play  
with AI-generated content, do not install this mod.

## ![Features](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/strip-features.png)

### The CCTV station

After landing, sit at the ship's CCTV station to watch the cameras and a radar of the facility.

![LethalCCTV camera feeds and radar at the CCTV station](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/lethalcctv/cctv-station-cameras.webp)

---

### The Cameras

Up to 24 cameras inside the facility feed the CCTV station, with one at the main entrance and one at each fire exit where a wall allows it. When security is active, a camera that spots you can call in a security drone. See Camera security and heat below.

![A player walking into view of the main entrance camera on the CCTV station monitor](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/lethalcctv/operator-feed.webp)

![LethalCCTV security drone](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/lethalcctv/security-drone.webp)

---

### The mainframe

Hacking into the mainframe will allow players to disable security, speak on an intercom, unlock stashes, stop monsters from coming out of vents for four minutes, highlight all loot, and more. Its CAMERAS page shows the camera feeds inside the facility too.

![LethalCCTV mainframe hacking](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/lethalcctv/mainframe-hacking.webp)

---

### Company stashes

Stashes are scattered throughout the facility, by default they hold two items from `Loot Pool`. Enter a stash's four-digit code as found in the mainframe, or open every stash from the mainframe. After logging in to the mainframe, select LOCKER CODES to see the codes, or OPEN STORAGE LOCKERS to open them all at once.

![Company stash code entered at its keypad, access granted and the door opening](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/lethalcctv/stash-unlock.webp)

### Camera security and heat

Chance for security to be active is determined by the risk level of the moon.

- 25% for D
- 40% for C
- 55% for B
- 70% for A
- 85% for S

The planet card shows "FACILITY SECURITY: ACTIVE" or "INACTIVE" on arrival.



When security is active, raising heat will set off a security response. Getting spotted on an active camera, breaking an active camera, or failing a mainframe hack will all raise heat. Cameras with an orange lens are active and will spot players when they remain in the FOV of the camera for too long. 

1. Heat 25%: a security drone hunts the spotted player.
2. Heat 50%: a security drone hunts again and the player is marked for 30 seconds. An extra monster can spawn from a vent at least 15 metres away, and monsters within 40 metres are steered toward the marked player while they are inside.
3. Heat 75%: a drone hunts again and a siren sounds for about 10 seconds. The lights go out, the main entrance and fire exits close, and a loud noise reaches monsters within 45 metres. The siren cannot sound again for 60 seconds.
4. Heat 100%: shutdown. Security doors close, the power is cut and the interior camera feeds are lost.

After each spotting, cameras cannot add heat for 10 seconds. After 60 seconds without one, heat falls by 0.5 per second.

### Configuration

The settings are in `BepInEx/config/com.y4ngz.company.lethalcctv.cfg`. The host decides security,
the mainframe and the stashes.

- **`General` / `Ship Starts With CCTV Terminal`**: whether the ship starts with the CCTV station.
- **`Security Systems` / `Security Enabled`**: camera security on or off.
- **`Mainframe` / `Enabled`**: the mainframe on or off.
- **`Company Stashes` / `Enabled`**: stashes on or off.
- **`Company Stashes` / `Loot Pool`**: the items stashes can draw as loot.
- **`Security Systems`**: the security chance and trip responses per risk level, `Heat Grace Seconds`, `Heat Decay Delay Seconds` and `Heat Decay Per Second`.

### Asset credits

- [https://sketchfab.com/3d-models/cctv-ea4b5571f08049adbe9069ebf71aeff8](https://sketchfab.com/3d-models/cctv-ea4b5571f08049adbe9069ebf71aeff8)
- [https://assetstore.unity.com/packages/3d/props/electronics/keypad-free-262151](https://assetstore.unity.com/packages/3d/props/electronics/keypad-free-262151)
- [https://assetstore.unity.com/packages/3d/props/industrial/hq-shipping-container-modular-203201](https://assetstore.unity.com/packages/3d/props/industrial/hq-shipping-container-modular-203201)

## ![Compatibility](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/strip-compatibility.png)

| Mod                     | What it adds                                                                                                                                                                                                                                |
| ----------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Contracted**          | Contract objectives show on the CCTV radar and feeds. The moon's contract risk sets how likely security is, and cameras cannot trip security during a Containment Breach.                                                                   |
| **Y4NGZ Upgrades**      | The Chameleon perk makes cameras slower to spot you. The Field Operations tablet lists the cameras, can switch one off and shows the stash codes. The Supervisor minimap marks the cameras, and the Employee File counts your time on CCTV. |
| **Better Armory**       | Its guns and ammo are in the default stash loot, and its gunfire damages cameras.                                                                                                                                                            |
| **Type05**              | Every Type-05 body is a feed at the station: what its head sees and who it hunts.                                                                                                                                                            |
| **OpenBodyCams**        | Every connected player gets their own named bodycam feed at the start of the CCTV station's feed list.                                                                                                                                      |
| **GeneralImprovements** | With Better Monitors, the camera feed and radar use its big screens.                                                                                                                                                                        |

## ![Bugs](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/strip-bugs.png)

Report bugs at [https://github.com/y4ngz313/LethalCCTV/issues](https://github.com/y4ngz313/LethalCCTV/issues).

## ![More music by Y4NGZ](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/strip-more-music.png)

- **[Keep Quiet](https://soundcloud.com/y4ngz/keep-quiet)**: recorded it whispering so i wouldn't wake anyone up. kept the take.
- **[R&M](https://soundcloud.com/y4ngz/r-m)**: made this in one sitting and never touched it again. scared i'd ruin it.
- **[voices](https://soundcloud.com/y4ngz/voices)**: almost thirteen minutes. i know. i couldn't find the part to cut.
- **[LONDON](https://soundcloud.com/y4ngz/london)**: 54 seconds. said what i needed to say.
