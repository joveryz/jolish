# Jolish 🐈

Select text anywhere on Windows or macOS, press a hotkey, and get a translation — plus, for English you wrote, a polished version and a review book of your mistakes to go over every day.

Named after JoJo the cat: **Jo** + English / polish.

Powered by the official [GitHub Copilot SDK](https://github.com/microsoft/copilot-sdk), so it runs on your existing Copilot subscription.

## Features

- **One hotkey** (`Ctrl+Alt+Q` by default) works in any app; the result pops up next to the cursor, with the AI credits it used shown in the corner.
- **Chinese → English**: three versions in different tones — Formal, Casual, Concise.
- **English → Chinese**: a streamed translation; technical terms stay in English.
- **Polish & Review** (English, automatic): alongside the translation, a polished version with changes highlighted, and a list of issues (grammar, unnatural expressions, sentences worth reusing) explained in Chinese. Pick the ones you want and click **Save**.
- **Ask** (`Ctrl+Alt+W`): a chat window to ask how to write something in English, with follow-ups to refine the answer and the chat's credit usage shown.
- **Review book**: built-in **Review** window (tray → Review…) to browse, filter, search, edit, delete and mark entries as mastered, plus a **Flashcards** mode. Also exported as a markdown file grouped by grammar category and workplace scenario.
- **API Server**: an OpenAI-compatible endpoint on `127.0.0.1`, so other apps — e.g. a browser extension that translates whole web pages — can use Copilot through Jolish (see [API Server](#api-server)).
- Light / Dark theme (follows the system by default), tray / menu-bar icon, start at login.

## Requirements

- Windows 10/11, or macOS
- [.NET SDK](https://dotnet.microsoft.com/download) 10 or later (on Windows, the one installed with Visual Studio works)
- A GitHub Copilot subscription and the GitHub Copilot CLI (`copilot`) on your `PATH` — needed once to sign in

## Getting started

### 1. Sign in (once)

Jolish keeps its Copilot credentials in its own folder, separate from your regular Copilot CLI sign-in. Run the sign-in command in a terminal and complete the browser sign-in. On Windows (PowerShell):

```powershell
$env:COPILOT_HOME="$env:LOCALAPPDATA\Jolish\copilot"; $env:COPILOT_DISABLE_KEYTAR="1"; copilot login
```

The tray menu item **Copy sign-in command** copies the right command for your system (on macOS it points `COPILOT_HOME` at Jolish's folder under Application Support).

> The SDK's isolated mode doesn't use the system keychain, so the token is stored as a file in that folder, readable only by your user. Don't sync or copy that folder.

### 2. Build and run

- **Windows**: double-click **`start-win.cmd`**. It stops any running Jolish, rebuilds a Release version into `publish-win\` (via `build-win.cmd`, which only builds), and starts it. Or from a terminal: `dotnet run --project src\Jolish.Desktop`.
- **macOS**: run `./start-mac.sh` in the repo. It stops any running Jolish, rebuilds `publish-mac/Jolish.app` (via `build-mac.sh`, which only builds and signs it ad hoc), and starts it as a menu-bar app. Grant Jolish **Accessibility** (and **Input Monitoring** if asked) in System Settings → Privacy & Security, for the hotkeys and reading the selection; after a rebuild, remove the old Jolish entry and add it again.

### 3. Use it

1. Select text in any app.
2. Press `Ctrl+Alt+Q` (on macOS: Control+Option+Q).
3. For English, the polished version and issues appear below the translation. To save issues to the review book, keep the ones you want checked and click **Save** (nothing is saved otherwise).

To ask how to write something, press `Ctrl+Alt+W`, type your question (Chinese or English) and press Enter. Follow up in the same window; **New chat** starts over.

The tray (menu-bar) cat has **Ask…**, **Review…**, **Open review.md**, **Settings…**, **Pause hotkeys**, the **API Server** status (requests and credits since Jolish started), **Reconnect to Copilot**, **Copy sign-in command** and **Exit**.

Jolish reads the selection by simulating copy (`Ctrl+C` / `⌘C`) and then restores the clipboard's text; other clipboard content (e.g. an image) is not restored.

## Settings

Saved in `settings.json` in Jolish's settings folder (`%APPDATA%\Jolish` on Windows):

| Setting | Notes |
|---|---|
| Model | Any model your account can use; a cheap, fast one is plenty. Usage is billed per token as GitHub AI Credits. |
| Hotkeys | Translate (`Ctrl+Alt+Q`) and Ask (`Ctrl+Alt+W`). Must include Ctrl, Alt or Win (Cmd on macOS), and be different. |
| Theme | System / Light / Dark. |
| Review book folder | Defaults to a sibling `jolish-data` folder (a private git repo, synced automatically) if it exists, else `data\` in the Jolish repo (git-ignored), or `%LOCALAPPDATA%\Jolish\data` when run from elsewhere. |
| Start with Windows / Start at login | |
| API Server | On by default: port `18000`, its own model (default chosen by Copilot), concurrency (default 4 requests at once, 1–16), and a key generated once on first start. |
| Prompt templates | Advanced; leave as-is to keep getting improved defaults. |

## API Server

While Jolish runs, it serves the OpenAI Chat Completions format at `http://127.0.0.1:18000/v1/chat/completions` (`stream` supported; `GET /v1/models` lists the configured model). Any app that accepts a custom OpenAI API URL and key can then use Copilot through Jolish's official SDK connection — no separate API key or proxy.

- It listens on `127.0.0.1` only, and every request needs the key from **Settings → API Server** (`Authorization: Bearer <key>`); **New key** replaces it.
- Each request runs in a fresh Copilot session with the caller's system prompt (no tools). The model is the one set for the API server; the request's `model` field is ignored, so callers can't switch to an expensive model.
- Usage is billed as AI credits like everything else; the tray menu shows the requests and credits since Jolish started. Translating a long web page sends far more text than a selection, so consider picking a cheap model for it in Settings (a two-paragraph batch costs about 0.005 credits with `claude-haiku-5.5`).

**Translate web pages with Immersive Translate** (沉浸式翻译): in its settings → Translation services → **OpenAI** → custom API settings, set the **API URL** to `http://127.0.0.1:18000/v1/chat/completions` (the full path) and the **API Key** to the Jolish key; the model name can be anything. Then pick it as the translation service. Other bilingual-translation extensions with an "OpenAI-compatible" service work the same way.

## Review book

```
jolish-data\           (or jolish\data\)
├── review.jsonl       source of truth, one entry per line
└── review.md          export, regenerated after every change — don't edit it
```

- Open **Review…** from the tray to browse, filter, search, edit, delete or mark entries as mastered (hidden unless "Show mastered"), or practise in **Flashcards** mode (Space shows the answer; 1 Again, 2 Got it, 3 Mastered).
- The model only analyzes the text; Jolish merges, deduplicates and renders the markdown itself.
- A repeated mistake increases its count once per day, so re-polishing a draft doesn't inflate it. A mastered mistake made again on a later day goes back into review.
- Entries keep your original sentences. This repo is public, so the review book must never be committed here: keep it in a **private** `jolish-data` repo cloned next to this one (`..\jolish-data`). When the review folder is a git repo, Jolish commits and pushes `review.jsonl` and `review.md` about 15 seconds after the last change (and on exit), so you can read `review.md` in the GitHub mobile app. Without it, Jolish uses the git-ignored `data\` folder.

## Privacy

- Selected text is sent to GitHub Copilot only when you press the hotkey. Text from other apps is sent only when they call the API server with its key.
- The log (`%LOCALAPPDATA%\Jolish\jolish.log`) records errors only — never selected text, API server requests or model output.
- At most 4,000 characters are sent per hotkey request (the API server accepts up to 1 MB per request).

## Development

```powershell
dotnet build
dotnet test
dotnet run --project src\Jolish.Screenshots   # renders every window (Light + Dark) into screenshots\
```

`Jolish.Screenshots` renders the windows off screen (Avalonia.Headless) with a sample review book in a temp folder and your settings (never saved). The Popup and Ask windows call Copilot (about 1–3 AI credits); add `--no-ai` to skip them, `--out DIR` to change the folder. On Windows, double-click **`gen-screenshots-win.cmd`** to render into `screenshots-win\`; on macOS, run `./gen-screenshots-mac.sh` (into `screenshots-mac/`). CI renders both (`--no-ai`) and uploads them as the `screenshots-win` / `screenshots-mac` artifacts, so you can see the macOS look without a Mac.

| Path | Contents |
|---|---|
| `src/Jolish.Core` | Platform-independent: settings, prompts, language detection, word diff, review book, Copilot SDK client, review-repo sync |
| `src/Jolish.Desktop` | The app (Avalonia + SharpHook, Windows and macOS): popup, Ask / Review / Settings windows, tray, themes, global hotkey, selection reading |
| `src/Jolish.Screenshots` | Off-screen screenshots of every window, for reviewing UI changes |
| `tests/Jolish.Tests` | Unit tests |
| `PLAN.md` | Design notes and decisions |

## Credits

The cat icon is the "Cat" emoji from [Fluent Emoji](https://github.com/microsoft/fluentui-emoji) by Microsoft, MIT license (see `src/Jolish.Desktop/Assets/fluentui-emoji-LICENSE.txt`).
