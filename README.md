# Dirt Town More Players

Host Dirt Town with up to **8 players** instead of 4.

- Only the **host** needs it. Friends join with the normal game.
- Changes the **running** game only. No game files are touched; restart the game without the app and it's back to 4.
- Finds what to change by **searching**, so it works with Dirt Town 0.1.0 and the December 2026 update, and should survive small updates.

> **Unofficial.** This is a fan-made mod, not made by or affiliated with the Dirt Town developers.

<p align="center"><img src="docs/app.png" alt="The Dirt Town More Players window, connected to the game and set to 8 players" width="446"></p>

**[Download the latest version](../../releases/latest)**

## Why this version?

The original mod was shared as an exe only. A program that changes another program's memory can understandably look suspicious when you can't see what's inside it.

**The main purpose of this version is to make the mod less suspicious by letting you see its source code.** Everything it does is in this repository, and every release is built from that code by GitHub, not uploaded by hand, so you don't have to take anyone's word for it. It also works with the December 2026 Dirt Town update, which broke the original.

## Download and use

1. Download the zip from the [**Releases**](../../releases/latest) page and unzip it.
2. Run `DirtTownMorePlayers.exe`. Nothing to install; it needs the .NET Framework 4.x that ships with Windows 10 and 11.
3. Pick how many players (4–8). Leave the window open (minimised is fine).
4. Start Dirt Town and host as normal.

### "Windows protected your PC"

Windows SmartScreen shows this for any program that isn't code-signed and hasn't been downloaded by many people yet. It isn't a virus detection. Don't just take that on trust: the next section shows how to check the download, or build it yourself.

## What it does, exactly

The whole mod is two C# files: [`src/GamePatch.cs`](src/GamePatch.cs), which does the work, and [`src/Program.cs`](src/Program.cs), which is the window. No obfuscation, no packing, no dependencies.

It changes **three single bytes** in the memory of the running `dirttown.exe`:

| Site | Game code | Before | After (8 players) |
|------|-----------|--------|-------------------|
| `cap`  | `cmp r8d, 3` / `jg <turn joiner away>`: the actual limit | `3` | `7` |
| `log`  | `mov edx, 4` / `lea rcx, "net: a joiner is turned away, the session holds %d players"` | `4` | `8` |
| `text` | `mov dword [rbx+8], -1` / `mov edx, 4`: the number sent to the turned-away joiner | `4` | `8` |

To find them, it reads the game's own code and looks for that log message, the one instruction that loads it, and the one jump that leads to it. Every site must match exactly one place, or the mod refuses to touch the game.

Windows calls it uses, all in `kernel32.dll`:

- `OpenProcess`: open `dirttown.exe` only, with read, write and query access.
- `ReadProcessMemory`: read the game's code to find the three sites.
- `WriteProcessMemory`: write the three bytes.
- `FlushInstructionCache`: tell the CPU the code changed.

Anti-virus heuristics sometimes flag programs that write to another process's memory, because malware does it too. Here it's limited to three bytes in the game, and you can read every line that does it.

Its only network use: when the window opens, it asks GitHub's public API which version of this mod is newest ([`src/UpdateCheck.cs`](src/UpdateCheck.cs)). If there's a newer one, a link to the Releases page appears. It **never downloads, installs or runs anything** by itself: you update by downloading the new version yourself. Nothing about you or your PC is sent, apart from the normal web request.

It does **not** write files (except a one-line settings file in `%LOCALAPPDATA%\DirtTownMorePlayers`), ask for administrator rights, run at startup, or touch any process other than `dirttown.exe`.

## Checking the download

Release builds are made by GitHub Actions from the tagged source ([workflow](.github/workflows/release.yml)), never uploaded by hand.

- **Build attestation:** each release exe carries a signed GitHub attestation linking it to the exact commit and workflow run. Check it with the [GitHub CLI](https://cli.github.com/):
  ```powershell
  gh attestation verify DirtTownMorePlayers.exe --repo PSYCHOdk1/DirtTownMorePlayers
  ```
- **Checksums:** each release has `SHA256SUMS.txt`. Compare with:
  ```powershell
  Get-FileHash DirtTownMorePlayers.exe
  ```
- **Build it yourself:** the build is deterministic, so your exe should have the same SHA-256 as the release built from the same commit.

## Building

You need the [.NET SDK](https://dotnet.microsoft.com/download) (any recent version, for its C# compiler) and the .NET Framework 4.7.2 reference assemblies (installed with Visual Studio, or the .NET Framework 4.7.2 Developer Pack).

```powershell
./build.ps1
```

The output is `dist/DirtTownMorePlayers.exe`.

## Command line

```text
DirtTownMorePlayers.exe --status              what the running game allows
DirtTownMorePlayers.exe --apply 8             set the limit once, then exit
DirtTownMorePlayers.exe --scan dirttown.exe   check a game exe on disk without running it
DirtTownMorePlayers.exe --check-update        ask GitHub whether a newer version is out
```

## Limits

8 is the maximum: the game's networking can't keep track of more.

## Credits

- **PSYCHO** made and uploaded the original Dirt Town More Players mod (v1.x). Version 2.0 is based on it: same idea, same three patch sites, same app. All credit for the original idea goes to them.
- **PSYCHOdk1** (a different person, despite the similar name) made and maintains version 2.0 and this repository.
- **Use of AI:** version 2.0 was made with the help of AI (Claude, by Anthropic). AI was used to analyse the original mod and the game update, write the updated search code, and set up the build and release workflow. The result was checked against the December 2026 game build before release, and every line is here for you to read.

## License

[MIT](LICENSE).
