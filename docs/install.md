# Install Dhun

Dhun turns speech into text in any app. Hold a key, talk, let go, and the text is pasted where your cursor is.

It hears you in one of two ways, and you pick in Settings:

- **Private**: runs on your computer. Nothing leaves it, there's no account or key, and it's free. You download it once (1.1 GB).
- **Live or Economy**: Google's Gemini, with your own Gemini API key. Live shows words while you talk.

**You don't need an API key.** Private mode works without one. A key is only for Live and Economy.

Every download is on the [latest release](https://github.com/unsubscribed-apps/dhun/releases/latest), with a `SHA256SUMS.txt` to check them against.

## Windows

Windows 10 or 11, 64-bit. You don't need admin rights.

1. Download and run [`Dhun-Windows-Setup.exe`](https://github.com/unsubscribed-apps/dhun/releases/latest/download/Dhun-Windows-Setup.exe).
2. If Windows says "Windows protected your PC", click **More info**, then **Run anyway**. Dhun isn't code-signed yet, so Windows doesn't know it.
3. Dhun installs for your account only and opens its settings. Later, open it from the Start menu, or from the bird icon in the tray (bottom right).
4. Pick how Dhun hears you:
   - **Use Private mode** starts the 1.1 GB download. You can keep working while it runs.
   - **Add a Gemini key** is for Live or Economy. See [Gemini key](#gemini-key-optional).
5. Hold **Right Ctrl**, talk, and let go. You can change the key in Settings. Caps Lock and Right Alt are the other choices.

Other keys:

- **Alt + the dictation key** pastes your last dictation again.
- Double-tap the key for hands-free dictation.
- **Esc** cancels.

To uninstall, go to Windows Settings > Apps > Installed apps > Dhun > Uninstall. Your settings stay in `%APPDATA%\Dhun`, and Private mode's download, your logs and history in `%LOCALAPPDATA%\Dhun`. Delete both folders to remove everything.

If you don't want to install anything, unzip [`Dhun-Windows-Portable.zip`](https://github.com/unsubscribed-apps/dhun/releases/latest/download/Dhun-Windows-Portable.zip) and run `Dhun.exe` from the folder.

## Mac (beta)

The Mac app is new. It needs macOS 14 (Sonoma) or later and a Mac with Apple Silicon (M1 or newer: Apple menu > About This Mac shows the chip). Intel Macs aren't supported yet.

1. Download [`Dhun-Mac-AppleSilicon.tar.gz`](https://github.com/unsubscribed-apps/dhun/releases/latest/download/Dhun-Mac-AppleSilicon.tar.gz) and double-click it. You get `Dhun.app` and a short how-to.
2. Drag `Dhun.app` into **Applications**.
3. Dhun isn't from the App Store or signed by Apple yet, so macOS blocks it the first time. Open **Terminal** and run:

   ```sh
   xattr -dr com.apple.quarantine /Applications/Dhun.app
   ```

   This removes the "downloaded from the internet" mark from Dhun only.
4. Open Dhun from Applications. It lives in the menu bar (the bird), not the Dock, and opens Settings the first time.
5. Under **Accessibility**, click **Open Settings** and switch Dhun on. This lets Dhun see the dictation key and paste for you.
6. Pick **Private** and click **Download**, or paste a Gemini key and click **Save**.
7. Hold **Right Option**, talk, and let go. The first time, macOS asks to use the microphone: click **Allow**.

Other keys:

- **Shift + the dictation key** pastes your last dictation again. **Paste last dictation** in the menu bar does the same.
- Double-tap the key for hands-free dictation.
- **Esc** cancels.
- Right Command and Fn also work as the dictation key. To use Fn, set System Settings > Keyboard > "Press 🌐 key to" to **Do Nothing**.

After you install a new version, macOS may stop recognising Dhun in the Accessibility list. If holding the key does nothing, open System Settings > Privacy & Security > Accessibility. Remove Dhun with **−**, then switch it on again from Dhun's Settings.

To uninstall, quit Dhun from the menu bar. Then delete `/Applications/Dhun.app` and the folder `~/Library/Application Support/Dhun`.

The Mac app shares the Windows app's speech engines, Private mode and safety checks: no lost dictations, and no text pasted from silence. It doesn't have some Windows extras yet: spelling hints from the screen, spoken edits ("scratch that"), learning from your fixes, history and Voice check. If something breaks, [open an issue](https://github.com/unsubscribed-apps/dhun/issues).

## Gemini key (optional)

1. Go to [aistudio.google.com/apikey](https://aistudio.google.com/apikey), sign in with a Google account and click **Create API key**.
2. Paste the key into Dhun's Settings. Dhun keeps it encrypted: DPAPI on Windows, the Keychain on a Mac.

On Google's free tier, Google may use what you send to improve its products, and people may review it. Use Private for anything sensitive. What each engine costs on a paid key: [docs/cost.md](https://github.com/unsubscribed-apps/dhun/blob/main/docs/cost.md).

## What leaves your computer

- **Private**: nothing. The audio and the text stay on your computer.
- **Live and Economy**: your audio goes to Google's Gemini API under your key. On Windows, names visible near the cursor (never the text around them) are sent as spelling hints.
- **Dhun's logs**: timings and errors only, never what you said. You can attach them to an issue if something goes wrong:
  - Windows: `%LOCALAPPDATA%\Dhun\logs`
  - Mac: Settings > Logs > Show

## If something's wrong

- **Nothing happens when you hold the key.**
  - Windows: check the tray for the bird icon. If it isn't there, start Dhun from the Start menu.
  - Mac: check that Dhun is switched on under Accessibility (see step 5 of the Mac install).
- **"Dhun hears only silence."** The microphone is blocked:
  - Windows: Settings > Privacy & security > Microphone.
  - Mac: System Settings > Privacy & Security > Microphone.
- **The text went to the wrong place.** Click where it should go and paste it again: Alt + the key on Windows, Shift + the key on a Mac.
- **Still stuck?** [Open an issue](https://github.com/unsubscribed-apps/dhun/issues) with what you did and what happened.
