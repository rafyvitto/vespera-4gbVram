# Vespera for Windows x64

**English** · [Español](README.es.md)

Vespera is a portable build of the LarpCity v1.2.4 compatibility layer that runs **GAME TITLE** from a copy the user supplies. It is tuned for mid/low-end PCs, specifically **6 GB VRAM GPUs with 16 GB RAM**, and for full keyboard-and-mouse play. It is distributed under GPL-3.0-or-later. The base comes from LarpCity, CNF's original `larp` and VIctory (Marvisak and contributors), with contributions from larp-dilih 1.2.3 / DropItLikeItsHot, GIMZZY v3.0.0, OceanDrive and Darner (TrustNo1 and contributors). XCL (ivall and contributors) served as a behavioral reference. [Credits](CREDITS.md) · [License](LICENSE)

**This repository contains no game files, code or assets.** You need your own copy of the game. Vespera is not affiliated with or endorsed by the game's developer or publisher.

## What Vespera changes

Reference hardware: Ryzen 5 5600H · RTX 3050 Laptop 4 GB · 24 GB RAM · 1080p, Series S profile, DLSS Balanced + NIS 0.4 + DLSS-FG 2×, ray tracing on.

### Changelog: 4 GB VRAM Build (`vespera-4gbVram`)

This fork (`rafyvitto/vespera-4gbVram`) extends Vespera's C# launcher and `crates/larp-gpu` D3D12 memory/streaming subsystems to run cleanly on **4 GB mobile GPUs (such as an RTX 3050 Ti Laptop)** while **preventing textures from dropping into blurry low-mipmap mode during gameplay**—keeping L1 dedicated VRAM safely below the ~3.68–3.8 GB hardware ceiling without triggering `DXGI_ERROR_DEVICE_REMOVED` crashes or WDDM eviction stalls.

| File | What Changed | Why It Was Changed |
| :--- | :--- | :--- |
| `crates/larp-gpu/d3d12ma/shim.cpp` | • Added dedicated `D3D12_HEAP_TYPE_CUSTOM` / `D3D12_MEMORY_POOL_L0` spillover pools (`pools_l0[2]` for standard and 4 KiB-aligned read-only non-RT/DS/UAV streamed textures, `>= 16 MiB` blocks, 1 spare) on discrete 4 GB GPUs.<br>• Tagged L0 allocations (`Holder::is_l0`, `unit = 0`) and exposed `larp_d3d12ma_l0_bytes` and `larp_d3d12ma_is_l0`. | Previously, all `Pool::Streamed` mip textures grew L1 VRAM unconditionally, forcing budgets to be crushed. Now hot textures stay in L1 VRAM (always reusing freed L1 slots first) while overflow read-only mip chains spill cleanly into L0 system RAM instead of thrashing WDDM. |
| `crates/larp-gpu/src/texheap.rs` | • Added `Policy::spill_l0` (enabled automatically on `<= 4.5 GiB` GPUs via `CARD_4GB`).<br>• Configured 4 GB cards with 8 MiB L1 slabs, 1 tight spare, 2 room spares, and 160 MiB/s live L1 compaction.<br>• Exposed `texheap::l0_bytes()` / `texheap::is_l0()` and counted L0 spillovers in `cardmem::PLACED_L0`. | Smaller 8 MiB L1 slabs reduce VRAM fragmentation, while L0 spillover lets full-resolution mip chains stay resident without exceeding 4 GB L1 VRAM. |
| `crates/larp-gpu/src/mips.rs` | • Split L0-resident kept mip textures (`Store::kept_l0`, `kept_l0_bytes`) from L1 VRAM kept textures (`Store::kept`, `kept_bytes`).<br>• Bounded L0 kept mips to `kept_l0_limit` (256 MiB default, unaffected by L1 VRAM squeeze, respecting `LARP_KEPT_MIPS_MB=0`). | Prevents L1 VRAM pressure from evicting L0-cached mips or miscounting L0 drops as L1 free space, giving instant high-res mip cache hits when turning the camera or revisiting areas. |
| `crates/larp-gpu/src/pager.rs` | • Added `FOUR_GB_CARD` (`3 GiB..=4.5 GiB`) to `auto_stream_budget` returning **2,600 MB** (`SIX_GB_STREAM_BUDGET`) instead of `card / 3`. | Below ~2,600 MB, the title's own budget fitter (`tex_stream_budget_lower_caps`) starves the streaming pool and forces roads, characters, and world textures into their lowest mip levels. With `texheap` L0 spillover capping L1 VRAM, 4 GB cards can safely stream at 2,600 MB. |
| `crates/larp-gpu/src/cardmem.rs` | • Removed the forced `TEXTURE_DROP` `0 -> 1` override so full texture detail (`0`) is respected.<br>• Scoped 4 GB headroom (`768 MiB` under dedicated VRAM → ~3,194 MiB budget / ~2,938 MiB L1 target on a 3050 Ti Mobile), `WALL_MARGIN_4GB` (`384 MiB`), and `may_place` (`70%`) via `cardmem::is_4gb_card()`, restoring upstream defaults (`256 MiB` wall margin, `96 MiB` reserve) on 6 GB+ cards.<br>• Added `PLACED_L0` telemetry to the periodic memory log line. | Eliminates silent texture downgrades and double-taxed L1 caps while keeping ~768 MiB+ headroom below the 4 GB hardware wall for Windows DWM, swapchain, and driver allocations. |
| `crates/larp-gpu/src/resource.rs` & `crates/larp-gpu/src/poolheap.rs` | • Properly gated committed-texture and Tier-2 alias-pool L0 spillover on `cardmem::is_4gb_card()` (or explicit `LARP_VRAM_BUDGET_MB`).<br>• Protected compute UAV surfaces (`0x4`) in L1 VRAM alongside render targets and depth-stencil buffers.<br>• Fixed `hostmem::committed` and residency priorities so L0 fallback allocations are accurately accounted under `Place::Pc` / `Priority::Low`. | Ensures 6 GB+ cards are unaffected, keeps GPU-written RT/DS/UAV surfaces in fast L1 VRAM, and keeps memory telemetry and WDDM residency priorities accurate. |
| `crates/larp-gpu/src/hostmem.rs` | • Accounted `texheap::l0_bytes()` in `Pool::Streamed` under `Place::Pc`. | Shows exact L1 VRAM vs. L0 system RAM split for streamed textures in logs and the performance overlay. |
| `launcher/Launcher.cs` & `launcher/Lang.cs` | • Added 8 MiB (`"8"`) to `heap_block`, `Settings.Apply4GB`, `Settings.Is4GBMode`, and the **4 GB profile (1080p)** button with English/Spanish strings.<br>• Updated the 4 GB preset to **Full textures**, **2,600 MB streaming budget**, **160 MiB kept mips**, `--card-budget 3200`, 8 MiB blocks, 1 spare, 160 MiB/s compaction, and frame generation off. | Aligns the one-click 4 GB launcher preset with the L0 spillover architecture so gameplay keeps full-detail mipmaps out of the box without overflowing 4 GB VRAM. |

Most new runtime switches are A/B flags (`LARP_FED_IN_PLACE`, `LARP_FED_UNLOCKED`, …) that default to the new behavior and are documented in their commit messages. Once a test confirms the new behavior, its flag is removed: Test #14 retired `LARP_MIP_EARLY_TEXTURES`, `LARP_MOVE_COPIES_CAP` and `LARP_DRAIN_ONCE`.

## First run

1. Extract the **whole** ZIP into a folder you can write to. Open **`vespera-launcher.exe`**. Its first start is a short setup window, in English unless you pick **Español**: select your GAME TITLE executable and check the essentials it set for your PC. It turns on DLSS on an NVIDIA RTX (FSR on other cards) and frame generation where the card has it: DLSS on an RTX 40 (2x) or RTX 50 (up to 4x), FSR 2x on other cards with 4 GB or more. The FPS limit is the one your PC holds steadily, 60 with 30 GB of RAM or more and 12 threads, 30 on the others: frame generation shows about twice that. The window also shows your RAM plus page file against the 36 GB a run needs and the free space on C:. **Skip** leaves it for later; every choice stays in the launcher. The runtime is `bin/vespera.exe`.
2. The ZIP includes `bin/shader-replace/`: the replacement shaders that keep RT shadows and reflections, compiled from this revision's own sources in `shaders/replace/`. Keep the folder next to `vespera.exe`; without it the runtime stops at startup. When building from source, `cargo build` writes them to `target/shader-replace/`. For an explicit test with the translated shaders, set `LARP_SHADER_REPLACE=0` in the launcher's **Further switches**; this mode loses RT effects.
3. Pick the console profile and the controls. A **6 GB VRAM (Series S 1080p)** profile is available. Press **Play**. The launcher can close once the game starts. **The first start prepares the shaders for your graphics card in two batches, and it happens only once: do not close the game.** The first (some 60,600 pipelines) runs at the profile screen, which does not respond until it is done. The second (some 22,900) runs at the loading screen, after the intro. Both say so on screen with the time left. When the first is done, Vespera advances past the start screen automatically and the game starts from its intro. To do it yourself with **Enter**, set `LARP_AUTO_START=0`.
4. The package keeps cache, data, logs and screenshots in `cache/`, `data/`, `logs/` and `screenshots/`. You can choose another folder for cache and data in the launcher. To use a batch profile, first run `1-Select-Game-Folder.bat`, then the `Play` file for Series S/X and your device. The ZIP already carries DLSS, Streamline, FSR, SDL3, the D3D12 runtime and the Visual C++ runtime: do not download DLLs from elsewhere. [Components and licenses](CREDITS.md)

## Quick controls

| Action | Vespera profile control |
|---|---|
| Open or close the map | Press **M** once. **Esc** or **P** open the pause menu and **V** changes the camera. |
| Drive | **W/S** accelerate and brake with a 400 ms ramp. **A/D** steer with a 140 ms ramp. **Space** is the handbrake. |
| Drive slowly or hang up the phone | **W + Ctrl** caps the throttle at 48 %. Release **W** and press **Ctrl** to send **B** (back or hang up). |
| Change radio station | Hold **Q** while driving. **Tab** or scroll up selects the previous one. **E** or scroll down selects the next one with the default wheel direction. |
| Confirm and move the sticks | **Enter** confirms. **I/J/K/L** move the right stick. In direct camera, **Alt + mouse** moves it too. The **Mouse4/Mouse5** side buttons drag the left and right sticks. |
| Take a screenshot | **F12** or **Print Screen**. A confirmation appears once the PNG is written. **Open screenshots** in the launcher opens `screenshots/`, with one `YYYY-MM-DD_HH-MM-SS/` subfolder per session. |
| Change theme or quit | In **F10 → Display → Menu** you can choose **Vespera (Vice Noir)**. To close, save your progress, select **Quit Game** and confirm a second time. |

**Hot-wiring or stealing a car.** When `[WASD] + (R)` appears, **(R)** is the right stick. Hold **Alt** and move the mouse in direct camera, hold **Mouse5** and drag, or use **I/J/K/L** (up, left, down, right). While you work that stick at the wheel, **WASD** switches automatically to the left stick in 360°: combine two keys for a diagonal. Releasing the right stick returns to normal driving. If a scene needs the on-foot scheme, **F5** turns it on manually and pressing it again restores driving. **F7** toggles first-person camera.

The editable profile is `controls.ini` in the ZIP root. In the source tree it is `docs/vespera/controls.ini`.

> The launcher is in English or Spanish. **Advanced → Language** sets it, together with the `F9`/`F10` menus, which have 11 languages (`--lang` / `LARP_LANGUAGE`); the launcher uses it when opened again.

## Updates

When the launcher opens, it checks this project's GitHub releases for a newer Vespera (**Advanced → Check for updates** turns this off). **Check for update**, in the main window beside **Open screenshots**, checks at any time; when a newer version is out, it becomes **Update to …**. Nothing is installed until you accept it. The launcher installs a release only when its description carries the project's digital signature. The ZIP must also match the size and SHA-256 that the description gives. It is unpacked into `.update/` (no file may leave that folder), and the launcher closes and opens again on the new version. `launcher.ini`, `cache/`, `data/`, `logs/` and `screenshots/` are never touched; if you edited `controls.ini`, yours stays and the new one is saved beside it as `controls.ini.new`. Close the game first: the launcher refuses to update while it runs. What was replaced is listed in `logs/update.log`.

## Verify your download

Download Vespera only from this repository's [Releases](https://github.com/JonathanMXO/vespera/releases). Each release lists the SHA-256 of its ZIP and of the two programs inside it (`bin\vespera.exe`, `vespera-launcher.exe`), in its notes and in `SHA256SUMS.txt`. Before running it, compare them in PowerShell with `Get-FileHash <file>`; if any differs, do not run it and tell us where you got it.

Vespera is open source: everything it does is in this repository. The programs are not digitally signed yet, so some antivirus engines and VirusTotal can show heuristic alerts. What those engines see, and why:
- **Code written into executable memory:** to run the console game, as any emulator does (not obfuscation).
- **Keyboard state:** for F9, F10, F12 and the keyboard controls.
- **Reads of its own memory:** for safe copies (`ReadProcessMemory` of its own process).
- **A debugger check:** only right before it closes on an error, so a developer can stop there.
- **Firmware tables:** the advisor reads the RAM's speed to warn when XMP/EXPO is off.
- **A copy of the launcher in the temporary folder:** run by the update to replace the files once the launcher closes.
- **Network:** the launcher reads two small files from this repository's releases to check for updates (Advanced → Check for updates turns it off); the game's own connections are kept on your PC.

There is no code for passwords, browsers, cookies or wallets.

## Requirements and memory

**Space on an SSD.** The game ~224 GB, Vespera 0.2 GB, the pipeline cache in `cache/` about 6 GB, and the graphics driver's shader cache up to ~25 GB on the system drive. With a 20 GB page file, keep about **50 GB free on C:** besides the game's space. Measured on a Ryzen 5 7535HS with 16 GB of RAM and a 6 GB RTX 4050 Laptop: the system's committed memory reached 28.8 GB, so RAM plus page file should add up to at least 36 GB.

## Known issues

- **Textures that take a moment to appear in fast-cut montages on 6 GB cards** (for example, the cinematic before the boat in chapter 1). Each cut jumps to a different place and the game must load new textures and models at once. With 6 GB, the memory for loading them is still full with the previous shot, so for a few seconds people show untextured or with their lowest-detail model. In normal play the camera moves continuously, which leaves time to free and load, so it only happens in those scenes. Cards with 8 GB or more have room to avoid it.


Windows 10/11 x64, a GPU with **DXR 1.1 ray tracing** (NVIDIA RTX 20 or newer, AMD RX 6000 or newer, Intel Arc) and 6 GB VRAM or more, and **16 GB RAM**. Without DXR 1.1 (GeForce GTX, RX 5000 and older) the game runs, but indoor places look dark and effects are missing: those cards are not supported. On NVIDIA, reserve the driver's shader memory once (first start → *Reserve NVIDIA memory*, or Advanced → *NVIDIA memory*): with its default 512 MiB the game can close with error `0x887A0005`. The Series S profile gives the game the console's 7.6 GB of title memory, and it fills it as the world streams in: the process reaching **7–8 GB of RAM** after a while of play is expected, not a leak. On a 16 GB PC close browsers and other heavy apps, and let Windows manage the page file (or give it at least 16–20 GB).

## Community and bug reports

- **Bugs:** [GitHub Issues](https://github.com/JonathanMXO/vespera/issues). In the launcher, **Prepare logs to report** makes the ZIP, shows it in its folder and copies your PC's details to paste beside it (or run `bin\vespera.exe zip-logs`); attach the `logs\larp-logs-*.zip` it writes (your Windows user name is stripped), with your GPU, driver, CPU, RAM and profile (`series-s` / `series-x`).
- **News and help:** [Fluxer](https://fluxer.gg/i4K1jnZd) · [Telegram](https://t.me/+Lcnu3ad0yzgwODMx) (also the **Fluxer** and **Telegram** buttons above **Play** in the launcher)
- The LarpCity links in the historical section below belong to the upstream project; please do not send Vespera reports there.

## Building from source

Requirements: Windows 10/11 x64, Visual Studio 2022 C++ Build Tools, the Windows 10/11 SDK and `dxc.exe`. The Rust toolchain is pinned in `rust-toolchain.toml` (**1.98.1**, `x86_64-pc-windows-msvc`).

```powershell
cargo test --workspace
cargo build --release -p larp          # runtime -> target\release\larp.exe (shipped as bin\vespera.exe)
.\scripts\build-launcher.ps1           # launcher -> target\launcher\vespera-launcher.exe
.\scripts\package-release.ps1 -DryRun  # print the ZIP manifest
.\scripts\package-release.ps1 -Version 1.2.5   # target\release-pkg\Vespera-windows-x64.zip + SHA-256, with its VERSION
.\scripts\sign-update.ps1 -Zip target\release-pkg\Vespera-windows-x64.zip -Version 1.2.5 -Notes "..."
```

`sign-update.ps1` writes `vespera-update.txt` and its signature `vespera-update.txt.sig` beside the ZIP. It signs them with the project's private key, which never goes into the repository, and checks the signature against the public key in `launcher/Update.cs`. Upload the three files as the release's assets: the launcher reads the latest release's two small files.

Set `DXC` to your `dxc.exe` and `LARP_DXC_JOBS` to cap parallel shader builds on 16 GB RAM PCs. See **[CONTRIBUTING.md](CONTRIBUTING.md)** for the upstream PR rules and CI checks.

<details>
<summary>Documentación histórica de LarpCity v1.2.4 (paquetes y enlaces del proyecto de origen)</summary>

## LarpCity (`larp`)

[![CI](https://github.com/larpcity/larp/actions/workflows/ci.yml/badge.svg)](https://github.com/larpcity/larp/actions/workflows/ci.yml)
[![Latest Release](https://img.shields.io/github/v/release/larpcity/larp?label=latest%20stable)](https://github.com/larpcity/larp/releases/latest)
[![License: GPL-3.0-or-later](https://img.shields.io/badge/license-GPL--3.0--or--later-blue.svg)](LICENSE)

**LarpCity** is a modified version of [VIctory](https://github.com/Marvisak/VIctory), a
compatibility layer that runs an Xbox Series title natively on Windows from
files the user supplies. LarpCity is its own project: it is not CNF's original `larp` ("CNF-Larp", the base it started from, see [Credits](#credits-contributors--license)) and not one of the other forks (`larp-amd`, `VIda-LARP`, `larp-amd-linux`, Darner, ...). A current LarpCity build shows `LarpCity vX.Y.Z` after the game's title in the window's title bar (LarpCity releases before v1.2.4 showed `larp NN fps` with no version; a build you compile yourself shows `LarpCity dev`) and writes a `LarpCity ... larp build vX.Y.Z` line to its log at start. The program and its files keep their names: `larp.exe`, the `Larp\` folder, `settings.ini` and every `LARP_*` variable.

**This repository contains no game files, code or assets.** You need your own
copy of the game. It is not affiliated with or endorsed by the game's
developer or publisher.

> **Questions, Saves & Setup Help:** Use **[GitHub Discussions (Q&A)](https://github.com/larpcity/larp/discussions)** or join **[Fluxer](https://fluxer.gg/AIsq2bg7)** (keep **GitHub Issues** for bug reports with `zip-logs`).
>
> **Want to Help Review or Contribute?** Read **[CONTRIBUTING.md](CONTRIBUTING.md)** and check the **[Maintainer & Triage Call (#909)](https://github.com/larpcity/larp/discussions/909)**.
>
> **Radicle P2P Mirror (backup if GitHub is unavailable):** **`rad:z2nvNqdyYH5xcH1zYiBKDdUS7C2cn`** — browse on **[app.radicle.xyz](https://app.radicle.xyz/nodes/iris.radicle.xyz/rad:z2nvNqdyYH5xcH1zYiBKDdUS7C2cn)** or clone directly via `rad clone rad:z2nvNqdyYH5xcH1zYiBKDdUS7C2cn` / `git clone https://iris.radicle.xyz/z2nvNqdyYH5xcH1zYiBKDdUS7C2cn.git`.

---

## Documentation Hub

| Guide | What It Covers |
|---|---|
| **[Releases — Which One Do I Download?](docs/releases.md)** | Stable vs AMD channels, FULL vs UPDATE zips, updating without recompiling shaders, verifying SHA-256 |
| **[Setup, Quick Start & Save Migration](docs/setup-and-quickstart.md)** | Required `Larp\` folder structure, `nv-profile`, VRAM presets (`series-s` vs `series-x`), laptop iGPU fix, save transfers, Vespera Launcher, [MFG Unlocker + Streamline](docs/setup-and-quickstart.md#6-mfg-unlocker-and-streamline-dlss-frame-generation) |
| **[Troubleshooting, Exit Codes & Crash Offsets](docs/troubleshooting-and-crashes.md)** | Instant fixes for `-2005270523`, `-1073741819` (AMD), `-1073740791` (`WaterTarget`), `-2147483645` (`+0x3e42541`, `+0x247af2d`, etc.) |
| **[Controls, Mouse & Keyboard, DualSense & Mods](docs/controls-and-input.md)** | Raw Input mouse capture, default PC action-game keys, custom [`controls.example.ini`](docs/controls.example.ini), native DualSense USB/BT, `mods\` loader |
| **[Community FAQ (Q&A)](docs/faq.md)** | Why RAM/FPS is better (UMA), Ray Tracing & resolution defaults, 5–10 min 8 GB crash fix, Profile Inspector `victory.exe` mistake, building from source |
| **[CLI & Environment Variables Reference](docs/environment-variables.md)** | Every `larp.exe` command and `LARP_*` environment switch |

---

## <a name="original-stock-source-vs-enhanced-fork"></a>Original Stock Source (CNF) vs. LarpCity

Both the **untouched original `larp` release (`1c2a608`)** and **LarpCity** (our enhanced build, the one this README describes) are preserved in this repository:

| Version | Branch / Release | Direct Source ZIP |
|---|---|---|
| **LarpCity (Recommended)** | [`main`](https://github.com/larpcity/larp/tree/main) / [**Latest Release**](https://github.com/larpcity/larp/releases/latest) | [Download LarpCity Source (.zip)](https://github.com/larpcity/larp/archive/refs/heads/main.zip) |
| **Original Stock `larp` by CNF (`1c2a608`)** | [`stock-original`](https://github.com/larpcity/larp/tree/stock-original) branch / `v1c2a608-stock-original` git tag (archive — not on the Releases page) | [Download Stock Source (.zip)](https://github.com/larpcity/larp/archive/refs/tags/v1c2a608-stock-original.zip) |

---

## 5-Step Quick Start

> **Easiest:** Download the **FULL** zip from [**Releases**](https://github.com/larpcity/larp/releases/latest) (e.g. `larp-v1.1.11-windows-nvidia-FULL.zip`, or `-linux-proton-FULL.zip`; AMD Radeon users use the latest **`-amd`** pre-release such as `v1.1.11-amd`) — it is the complete ready-to-run `Larp\` folder (`configure.cmd`, `series-s.cmd`, `series-x.cmd`, `bin\larp.exe`, `bin\dlss\`, `bin\fsr\`, `bin\D3D12\`, `bin\shader-replace\`). This is LarpCity's complete package: no CNF base package or files from another fork are needed. Extract it, run `configure.cmd` once (point it at your own game folder), then `series-x.cmd` / `series-s.cmd`. The smaller **UPDATE** zip (`~15.7 MB`) is only for people who already have a working `Larp\` folder (it replaces `bin\larp.exe` and keeps saves, settings, and shader cache intact).

1. **Extract the FULL release zip** (or, if updating, extract the UPDATE zip over your existing `Larp\` folder).
2. **Run `configure.cmd`** and select your unpacked game folder (containing `game_scarlett_master.exe` and `.rpf` files).
3. **NVIDIA GPUs — Set Shader Heap once.** In File Explorer, Shift-right-click the extracted folder containing `configure.cmd` and select **Copy as path**. Open **Windows PowerShell as Administrator**, type `cd -LiteralPath ` (including the space), paste the quoted folder path, and press Enter. From that folder run:
   ```powershell
   .\bin\larp.exe nv-profile --mb 2048
   ```
   Use `--mb 1024` for 8–10 GB VRAM cards. Run `.\bin\larp.exe nv-profile` from the same folder to check the setting.
4. **Laptops / CPUs with Integrated Graphics:** Go to **Windows Settings > System > Display > Graphics**, add `Larp\bin\larp.exe`, and set it to **High Performance** (your dedicated GPU).
5. **Launch via `series-s.cmd`** (recommended for 8–12 GB VRAM) or **`series-x.cmd`** (16 GB+ VRAM). **Wait for the shader compilation counter at the top of the window to reach 100%** — keyboard, mouse, and controller input are intentionally held until compilation finishes!

---

## Fast Self-Diagnosis (Most Common Issues)

*(Full details and register/offset tables in **[docs/troubleshooting-and-crashes.md](docs/troubleshooting-and-crashes.md)**.)*

| Symptom / Error | Cause & Fix |
|---|---|
| **`exit -2005270523`** (`0x887A0005` after loading screen) | **GPU Device Removed.** On NVIDIA, run `& "C:\path\to\Larp\bin\larp.exe" nv-profile --mb 2048` (or `1024`) from **Admin PowerShell**. On 8–12 GB cards, use `series-s.cmd` and set `stream_budget = 2500` in `options.ini`. |
| **`exit -1073741819`** (`0xC0000005` on **AMD RX 9060 XT / 9070 / 9070 XT**) | If the fault is in **`amdxc64.dll`** during shader compilation, update to the newest **Windows AMD** package from the **AMD Radeon [Test]** pre-release and clear `Larp\cache` before relaunching. See [release channels](docs/releases.md#channels). |
| **`exit -1073740791`** (`WaterTarget: no host copy`) | **Wrong GPU or out of VRAM.** Force `Larp\bin\larp.exe` to **High Performance** in Windows Graphics Settings (fixes laptops/iGPUs), launch `series-s.cmd`, and set `stream_budget = 2000` in `options.ini`. |
| **`exit -2147483645`** (`+0x3e42541` in `crashes.log` after title screen) | **Missing texture DB file.** Verify `<game_dir>\data\ttdb\graphics\ttdb_graphics.ttpf` (`34,411,776` bytes) exists — incomplete game dumps sometimes omit the `graphics\` subfolder. |
| **`exit -2147483645`** (`+0x247af2d` at `System Init`, Frame 0) | **Custom output resolution assert.** **Fixed in [v4+](https://github.com/larpcity/larp/releases/latest)** (`2560x1440`, `1920x1080`, `1664x936`, `1280x720` now launch cleanly via legacy UI layout + 2 MiB-aligned UI pool sizing). On older builds, delete `resolution = ...` from `settings.ini`. |
| **`Error: no replacement shaders: none of these folders exists`** | You ran `larp.exe` outside the full Larp package. Place `larp.exe` inside **`Larp\bin\`** next to `shader-replace\`, `dlss\`, and `fsr\`, and launch via `series-s.cmd` / `series-x.cmd`. |
| **Keyboard / Mouse / Controller doesn't respond at startup** | Wait for the pipeline compilation bar at the top of the screen to finish! For DualSense/controllers, also **close Steam and DS4Windows** so they don't hijack the controller. |
| **Where is `controls.ini`? / How to transfer Darner saves?** | `controls.ini` is optional — copy [`docs/controls.example.ini`](docs/controls.example.ini) to `Larp\controls.ini` to customize keys. For saves, copy **both** `saves\` and `storage\` into `Larp\data\7952987A\` ([guide](docs/setup-and-quickstart.md#4-migrating-game-saves-darner--victory--foxhound--larp)). |
| **Missing voice audio on phone calls** | **Fixed in [`v2026.12.05-enhanced-v5`](https://github.com/larpcity/larp/releases/latest) and later releases** — ported `DECODE_CONVERT_OPUS` + `CONVERT_PCM` sample-rate conversion (`xapu.dll`) and XMA2 overlap carry/resume (`acphal.dll`). Update `Larp\bin\larp.exe` to the latest release. |

---

## Reporting Bugs (`larp zip-logs`)

If you hit an issue not covered above, generate a sanitized log archive (your **Windows username is automatically stripped**):

```powershell
& "C:\path\to\Larp\bin\larp.exe" zip-logs
```

Attach the generated `Larp\logs\larp-logs-*.zip` along with your GPU, driver version, CPU, RAM, and launcher (`series-s` / `series-x`) in **[GitHub Issues](https://github.com/larpcity/larp/issues)** or our **[Fluxer Community Channel](https://fluxer.gg/AIsq2bg7)**.

---

## What's Added in LarpCity (Up to v1.1.11 / v1.1.11-amd)

### Recent Release Highlights
- **v1.1.11 (Current Stable — Windows NVIDIA + Linux/Proton, Cache: NONE from `v1.1.7`–`v1.1.10`):**
  - **Hot Drawn-Pipeline Residency (`drawn-pipelines.txt`):** Records only the graphics pipelines actual draws use (zero hot-path lock contention, saved every 20 s and on exit) and keeps that hot subset resident from your 2nd launch onward — eliminating first-use driving hitches on 16–32 GB PCs without needing 64 GB RAM. Includes a built-in 4 GiB Windows commit-headroom OOM guard, `LARP_PRELOAD=1` skip, and `LARP_KEEP_DRAWN_PIPELINES=0` opt-out.
- **v1.1.11-amd (AMD Radeon [Pre-release Test]):**
  - Includes everything from `v1.1.9` + `v1.1.10` + `v1.1.11` (`#819` float null UAV, `drawn-pipelines.txt`, +12% FPS speedups, direct mouse camera, Series S 4K UI cap, auto TAA bypass with FSR, since reverted) **plus**:
  - **Pixel-shader `WaveReadLaneFirst` heap-index scalarization (#906, `LARP_HEAP_FIRST_LANE=1` on Windows AMD):** targets remaining `0x887A0006` low-VA view-heap page faults on RDNA 2/3/4 (`#151`, `#636`, `#430`) without touching compute shaders.
  - **AMD `amdxc64.dll` compiler-crash survival (#669, `LARP_COMPILER_GUARD=1`):** catches parallel compiler access violations (`#208`) on worker threads, records bad keys to `warm-bad.txt`, replaces the worker, and caps default AMD workers at 8.
  - **Opt-in AMD Radeon Anti-Lag 2 (#671, `F10 -> antilag2` or `LARP_ANTILAG2=1`)** and **Windows-only `LARP_NO_LIVE_QUADS` gate (#1039)** fixing `#1087` rainbow glass/glow on RDNA 4 under Linux/Proton.
- **v1.1.10 (Cache: NONE):**
  - **Direct 1:1 mouse camera ON by default** for KBM (`LARP_MOUSE_CAMERA=stick` or `0`/`off` to restore right-stick emulation).
  - **Series S 4K UI overlay swapchain cap (#1071)**, **Series X shorthand sub-4K presets & virtual-HUD UI pool fix (#1024)**, **automatic game TAA bypass with DLSS/FSR/DittoSR (#518, `LARP_KEEP_GAME_TAA=1` opt-out)** (since reverted: under DLSS/FSR/DittoSR the title runs its FidelityFX path instead of TAA2, so there is no second temporal pass to bypass; `taa` at `default` now keeps the title's own value and `LARP_KEEP_GAME_TAA` is gone), **Series S mode 7→6 TAA2 fallback & auto-detected `dlss\`/`fsr\` folders (#444)**, **built-in RTX 40/50 MFG Unlocker `2x`–`6x` (#640)**, **F10 Streamline/larp FG pacing switch (#503)**, **opt-in warmed graphics pipeline residency (#915, `LARP_KEEP_GRAPHICS_PIPELINES=1`, 64 GB+ RAM)**, **bounded parallel DXC builds (#531)**, and 14 maintainer-merged CPU/memory/stability fixes (`#768`, `#778`, `#805`, `#809`, `#911`, `#914`, `#934`, `#939`, `#940`, `#1095`, `#1096`, `#1106`, `#1111`, `#1127`).
- **v1.1.9 (Cache: NONE):**
  - **Measured RTX 3070 Ti A/B speedup:** **+12% median FPS** (`20.9 → 23.4`), **-20% p95** (`60.3 → 48.0 ms`), **-21% p99** (`66.6 → 52.7 ms`), **-41% longest spike** (`714.5 → 420.6 ms`) via once-per-submission buffer uploads, AVX2 shadow diffing, lock-free `RangeSet`, and DirectStorage scratch reuse (`#926`, `#899`, `#820`, `#811`, `#827`, `#868`, `#866`).
  - **RTX 5090 / Blackwell world-entry crash fix (#819)** (typed null UAVs match float channel formats), **8–12 GB VRAM pressure relief (#887, #641 `LARP_KEPT_MIPS_MB=512`)**, stale DLSS history reset (`#590`), and opt-in `LARP_REFLEX_SLEEP=0` (`#871`, `#770`).
- **v1.1.8 (Cache: NONE):**
  - Progressive host RAM leak fixed (`#795`, `#826`), 5-second periodic stutters removed (`#464`, `#497`), audio stutter/crackle fixed (`#515`, `#860` `LARP_AUDIO_LOCK=1`), hybrid-GPU laptop auto-selection (`#852`), DualSense R2 stuck-trigger fix (`#875`), 240Hz+ DSC borderless fix (`#804`), native `5120×1440` (`#508`), reversible F10 performance preset (`#824`), Linux/SteamOS/Proton `#755`/`#738`/`#720`/`#498`, and `v1.1.8-amd` live-quads breakthrough (`#353`/`#430`).
- **v1.1.7:** driver/adapter/PIX-scoped Windows PSO blobs (`#376`), NVIDIA 616.x 40–139 GB `ptxas` OOM leak fix (`#249`/`#452`), RAM-aware 9/12 pipeline workers (~8% faster cold compile) + blob-writer exit flush, configurable `LARP_PIPELINE_CACHE_DIR` / `pipeline_cache_dir` (`#512`), MFG Unlocker auto-Streamline backend (`#492`/`#438`/`#473`), per-minute `memory:` diagnostics (`#468`), Agility SDK loader (`#139`), crash stack-dump/watchdog switches (`#140`), full mouse button mapping, and optional Defender cache exclusion `.bat`.
- **v1.1.3 – v1.1.6:** `#335` BRDF/LUT drop fix, `#240` d16 integer view fix, `#227` dual-heap (1M + 2M) replacement shaders across all channels, `#153` vehicle auto-center & handbrake, `#296` live ultrawide HUD placement/scale, `#247` AMD loop register reduction, `#320`/`#301`/`#306` cross-page shader/readback/hot-path perf, `#309` `LARP_SKIP_INTRO`/`LARP_SKIP_BINK`, `#211` frame-82 audio lock fix, BC7 texture decode fix, native `3440×1440`, tabbed `F10` menu + live Controls editor, black ground tiles & save safety fixes.
- **v1.0.6 – v1.1.2:** FULL ready-to-run zips, FG UI/HUD exclusion, MVFG any-GPU frame gen, Streamline FG, DittoSR, direct 1:1 mouse camera & world-map mouse, first-person view (`F7`), wave64 stall-guard retry, Wine/Proton fixes, phone-call Opus/XMA2 audio fix, custom resolutions (`1440p`/`1080p`/`936p`/`720p`), water mosaic fix, aspect-ratio pillarbox, and 9-language UI localisation.

### Core Built-in Features
- **11-Language UI Localisation (`--lang` / `LARP_LANGUAGE` / `F10` Language Menu):** English, Deutsch, Français, Español, Italiano, Polski, Português (Brasil), Русский, Türkçe, 简体中文, and 繁體中文.
- **Full Mouse & Keyboard + Live `F10 → Controls` Editor (`LARP_CONTROLS=auto|mnk|pad`):** Raw Input mouse look, direct 1:1 camera, world-map mouse, full mouse-button bindings, keyboard driving toggle, and custom `controls.ini`.
- **Native DualSense / DualSense Edge / DualShock 4 HID** (USB & Bluetooth) with rumble, lightbar (`LARP_DS_LIGHTBAR`), adaptive triggers (`LARP_DS_TRIGGERS=1`), and PlayStation / PC keycap prompts (`LARP_PROMPTS=auto|playstation|keys|xbox`).
- **Upscalers & Frame Gen:** DLSS, FSR, DittoSR, MVFG, NVIDIA Streamline FG (`LARP_FG_BACKEND=streamline`, or picked automatically when `LARP_MFG_UNLOCKER=1` and the Streamline files are present), Reflex, HDR10 (`LARP_HDR=1`), live Exposure slider, and `LARP_MFG_UNLOCKER=1`. The multiplier is chosen in the MFG Unlocker menu (Backspace by default), not only in `F10`. Setup: [docs/setup-and-quickstart.md](docs/setup-and-quickstart.md#6-mfg-unlocker-and-streamline-dlss-frame-generation).
- **Built-in Tools:** `larp nv-profile` (auto NVIDIA shader heap without Profile Inspector), `larp zip-logs` (sanitized log packager), startup hardware/driver advisor, `mods\` DLL/ASI loader, and `LARP_TRAINER=1`.

---

## Building from Source

Requirements: Windows 10/11 x64, Rust (`stable`), Visual Studio 2022 C++ Build Tools, and Windows 10/11 SDK (`dxc.exe`).

```powershell
$env:RUSTUP_TOOLCHAIN = 'stable'
cargo test --workspace
cargo build --release -p larp
# Then copy target\release\larp.exe into your Larp\bin\ folder!
```

See **[CONTRIBUTING.md](CONTRIBUTING.md)** for PR rules, CI checks, and how to join our triage/reviewer team.

---

## Credits, Contributors & License

### Upstream Foundations
- **CNF (`larp` commit `1c2a608`, `GPL-3.0-or-later`)** — original `larp` base preserved untouched on the [`stock-original`](https://github.com/larpcity/larp/tree/stock-original) branch.
- **[VIctory](https://github.com/Marvisak/VIctory)** by Marvisak and contributors (`GPL-3.0-or-later`).
- **[Darner](https://github.com/tyr0nsur/Darner)** and contributors (`GPL-3.0-or-later`) for DualSense HID, button prompts, `nv-profile`, HDR10, exposure, AMD `amdxc64` fixes, phone audio, direct mouse camera, and Z-ROX controller hold.
- **[XCL](https://github.com/ivall/xcl)** by ivall and contributors (`GPL-2.0-only`) as behavioral reference.

### Community Contributors & Maintainers
Huge thanks to everyone whose PRs, debugging, DRED/RGD captures, and hardware testing made LarpCity possible:
- **Core Reviewers, GPU, Shaders, Memory & Stability:** `@vanya890`, `@ZerefDragnee1l`, `@Kal0s-design`, `@weidana678-star`, `@snakeed`, `@erdtreefaithful`, `@yyc160`, `@kadiratesdev`, `@ambrosia-works`, `@Lakanya`, `@smacket-dev`, `@prikhi`, `@SteamEngineAmur`, `@ExzoTikStyle`, `@unluckiestly`, `@mikakod`, `@az1111mb`, `@HolyRoses`, `@DriifterSelf`, `@Logan1h`, `@iws322112`, `@rtho782`, `@kirksw`, `@talfour`, `@Sans0001010`, `@owsware`, `@Bud-Open`, **Mitto** (`drawn-pipelines.txt` hot-PSO residency design).
- **AMD RDNA Debugging, Live-Quads Breakthrough & Community Forks:** `@Dyll-Dot`, `@Skilletz-ttv`, `@Spo7ty`, `@iceboerg00` (`larp-amd`), `@Bov3rs` (`larp-amd`), `@Zelbrad` (`VIda-LARP`), `@StormicK` (`larp-amd-linux`), `@MrStuffnStuff` ([`MrStuffnStuff/larp-amd-linux`](https://github.com/MrStuffnStuff/larp-amd-linux)).
- **Linux / SteamOS / Proton:** `@cadae`, `@r32601366`.
- **Controls, Input, Ultrawide, UI & Localisation:** `@greedtv92`, `@IndianStalker`, `@Kassadd`, `@860776819`, `@Logard0`, `@Lynat1k`, `@Wraithstalker90`, `@H-Bole`, `@Magn-coder`, `@SheppardX`, `@Omnicrash`, `@compl3xity1337`.
- **Fluxer Community Moderators:** **Xinsys** (`Xinsys#6772`) and **NotPecunia** (`9soqko#7988`).

Licensed under **GPL-3.0-or-later**. See [LICENSE](LICENSE).

</details>
