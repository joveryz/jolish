# Jolish — Select-to-translate + English polishing app — Plan

> Status: MVP implemented (`src/Jolish.Desktop`, Windows + macOS) and verified end to end on Windows.
> Name: **Jolish** = Jo (JoJo the cat) + English / polish

## 1. Goal

Select any text on Windows or macOS and press one hotkey:

- **Chinese** → translated into English
- **English** → translated into Chinese; optionally polished, with feedback on my mistakes saved to a review book for daily review

## 2. Key decisions

| Topic | Decision | Why |
|---|---|---|
| Model access | Official **Copilot SDK** (`Microsoft.Copilot.SDK`) | Uses the existing Copilot subscription and complies with the ToS; no reverse-engineered proxy (account-ban risk) |
| Account | Company Copilot seat | Work use; enterprise data protection |
| Billing | Tokens charged as GitHub AI Credits (usage-based billing since 2026-06) | One translation ≈ 0.1 credit; negligible for personal use |
| Deployment | Local only | Reading the selection must happen locally; the cloud adds token management and possibly a security review |
| Stack | C# / .NET + Avalonia, SharpHook | One codebase for Windows and macOS (see §8) |
| Language | All UI, code, logs and docs in English | Only the Chinese translation output and the polish explanations are in Chinese |

## 3. Interaction

### 3.1 Trigger

- A **single hotkey**, default `Ctrl+Alt+Q`, configurable in Settings.
- The selection is routed by language: Chinese if CJK makes up more than 30% of the text, measured in word-equivalents (1.5 CJK characters ≈ 1 English word), so Chinese sentences full of English tech terms still count as Chinese.
- At most 4,000 characters are processed (guards against accidentally sending a huge selection).

### 3.2 Chinese input

Three English versions with different tones (Formal / Casual / Concise), each with a 📋 copy button. This step uses structured JSON output, so it is not streamed; it appears after a few seconds.

### 3.3 English input

1. The Chinese translation is shown first (streamed) 📋
2. **Polish & review runs automatically**, in parallel with the translation (separate sessions; each section retries on its own):
   - Polished English with a diff against the original 📋
   - Issue list: `[Type · Tag] ❌ original → ✅ corrected` + an explanation in Chinese, each with a checkbox (**all selected by default**)
   - Nothing is saved until **[Save]** is clicked; only the selected issues go into the review book

### 3.4 Popup

```
┌────────────────────────────────────────────────┐
│ 🐈 Jolish · English to Chinese            📌 ✕ │
├────────────────────────────────────────────────┤
│ ▸ Original                                     │
│ Chinese                                     📋 │
│ 我们需要讨论一下 ingress 的配置。              │
├────────────────────────────────────────────────┤
│ Polished (1)                                📋 │
│ We need to discuss ~~about~~ the ingress config│
├────────────────────────────────────────────────┤
│ Issues (1)                                     │
│ ☑ [Grammar · Transitive/intransitive verbs]    │
│   ❌ discuss about → ✅ discuss                │
│   discuss 是及物动词，后面直接接宾语           │
│ [Save]  1 of 1 selected                        │
└────────────────────────────────────────────────┘
```

- Appears next to the mouse cursor.
- The header shows the AI credits this popup has used so far (all calls, including retries), from the SDK's per-call `AssistantUsageEvent` (`CopilotUsage.TotalNanoAiu`; 1 AIU = 1 AI credit = $0.01; verified against the model's token prices). A "+" means some call didn't report its cost. Measured for one English popup (translation + polish): ~0.54 credits with the default `claude-sonnet-5.5`, ~0.11 with `claude-haiku-5.5`; polishing is most of it.
- Closes on Esc or when it loses focus; 📌 pins it open.
- No "replace original text"; copy only.
- **Light / Dark theme**: follows the system theme by default (live), or can be forced to Light or Dark in Settings.

### 3.5 Ask window

A second hotkey, default `Ctrl+Alt+W` (configurable; also tray → Ask…), opens a chat window for asking how to write something in English (e.g. "How do I politely remind a teammate to review my PR?").

- Free-form, streamed answers: ready-to-use English wording first, short notes in Chinese; plain text (no Markdown).
- **Follow-ups** refine the previous answer (one live session per conversation). **New chat** drops the context so tokens don't keep growing.
- Each answer shows its own cost next to its copy button, and the bottom bar shows the chat total (reset on New chat). Measured with the default model: ~0.6 credits for a question, ~0.5 more for a follow-up.
- Unlike the popup, it stays open when focus moves away (copy, paste elsewhere, come back to follow up). Esc or ✕ closes it; pressing the hotkey again brings back the same window.
- A separate hotkey (instead of "hotkey with nothing selected") avoids misfires in editors such as VS Code, where Ctrl+C with no selection copies the whole line.

## 4. Review book

### 4.1 Storage

```
..\jolish-data\         (private git repo; else <repo>\data\, git-ignored; configurable in Settings)
├── review.jsonl        ← raw data, one issue per line; the single source of truth
└── review.md           ← fully regenerated from the jsonl after every change
```

- Default location: find the Jolish checkout by walking up from the exe to `Jolish.slnx` (works for both `bin\` and `publish-win\`); use the sibling `jolish-data` folder if it exists (the private repo `joveryz/jolish-data`), else the checkout's `data\` folder. Outside a checkout it falls back to `%LOCALAPPDATA%\Jolish\data`.
- The Jolish repo is **public**, so `/data/` is in `.gitignore` and must never be committed.
- **Auto sync** (`ReviewSync`): when the review folder is a git repo, every change schedules `git add review.jsonl review.md` → commit (`chore(review): sync <time>`) → `git push origin HEAD`, 15 s after the last change (batched, in the background, one at a time) and on exit. Git runs with `GIT_TERMINAL_PROMPT=0` and SSH `BatchMode=yes` so it never waits on a hidden prompt; failures are logged and shown once per failure streak.
- Example sentences are **not anonymized**; the original sentences are kept. Because they contain work content, keep the folder off cloud drives and GitHub.
- Deduplication: an issue matches an existing entry by `(type, pattern)`; as a fallback (the model doesn't always phrase patterns identically) by the same mistaken fragment — `(type, tag, original)` for grammar/expression, and the original sentence (either one containing the other) for sentences. On a match: put the new example first in `examples` (keep at most 2) — no new entry.
- `count` = **number of distinct days** the mistake was seen. Re-polishing a draft on the same day never inflates it (the popup reports those as "already saved").
- If any line in `review.jsonl` fails to parse, writing is refused so a rewrite can never silently drop data.

### 4.2 Update flow (AI only analyzes; the app merges and renders)

```
① AI (one request): original text + grammar categories + existing scenario tags + existing patterns
   → JSON { polished, issues[] } (only the new issues from this text)
② App: read review.jsonl → dedupe / merge by (type, pattern) → write back
③ App: render all entries from a template → overwrite review.md
```

- **The AI never edits the markdown**: otherwise token cost grows with the file, and entries could be dropped or altered silently.
- **Grammar tags come from a fixed list** (in the prompt; the AI must pick one; anything else becomes `Other`): Articles, Tenses, Prepositions, Subject-verb agreement, Singular/plural, Transitive/intransitive verbs, Verb forms, Clauses, Word order, Conjunctions, Spelling, Punctuation, Other.
- **Scenario tags** are open-ended English labels (e.g. Starting a discussion, Status update, Asking for help). Each request includes the existing scenario tags and asks the AI to reuse one when it fits.
- **`pattern`** is written by the AI as a generalized rule (e.g. `discuss about x → discuss x`) and is the primary dedupe key. Each request includes up to 150 existing patterns (most frequent first) and asks the AI to copy one verbatim when it is the same kind of mistake.
- The top of `review.md` says "Generated — do not edit"; edit `review.jsonl` instead.
- Possible later: a manual [Tidy up] button that asks the AI to merge similar tags in one go (not in the MVP).

### 4.3 Issue data shape

```json
{
  "id": "…",
  "type": "expression | sentence | grammar",
  "tag": "Starting a discussion | Articles | …",
  "tagZh": "发起讨论 (scenario tags only; grammar uses fixed names)",
  "pattern": "discuss about x → discuss x",
  "examples": [
    { "original": "discuss about the config", "corrected": "discuss the config" }
  ],
  "explanation": "discuss 是及物动词，直接接宾语",
  "translation": "(sentence only) Chinese meaning",
  "count": 1,
  "mastered": false,
  "firstSeen": "2026-12-10T20:15:00-08:00",
  "lastSeen": "2026-12-10T20:15:00-08:00"
}
```

- `expression`: a phrase or more natural wording; `tag` = workplace scenario
- `sentence`: a whole sentence worth reusing (from the polished text)
- `grammar`: a grammar mistake; `tag` = grammar category

### 4.4 review.md layout

The whole book every time (no daily subset): short lists, no tables.

```markdown
# Jolish Review Book · 复习本

86 items · updated 2026-12-10 20:15

## Natural expressions · 地道表达
### Asking for help · 请求帮助 (3×)
- ❌ Can you help to check → ✅ **Could** you **take a look at**

## Sentences to reuse · 好句子
- `Heads-up · 提前告知` **Just a heads-up that the deployment is delayed to Friday.**
  > 提前说一声，部署推迟到周五。

## Grammar · 语法
### Articles · 冠词 (7×)
- ❌ restart pod → ✅ restart **the** pod (×7)
  > 特指某个 pod 时要加 the
```

- Expressions are grouped by **scenario**, grammar by **category**, both sorted by total `count` (most frequent first).
- Headings are bilingual (English · Chinese). Grammar categories use fixed Chinese names (`ReviewLabels`); scenario tags use the Chinese name the model returned the first time (`tagZh`).
- Emoji only mark wrong / right (`❌ wrong → ✅ right`, inserted words in bold); headings and counts have none.
- The markdown is re-rendered on every change and on app startup (so layout changes apply to existing data). It is an export; the Review window is the main way to use the book.
- Mastered entries are left out of the main sections and listed in a final **Mastered · 已掌握** section.

### 4.5 Review window

Tray → Review… (or the popup's "Open review book" link). One window, reused.

- **Browse**: same grouping as review.md (shared `ReviewBook.Sections`), bilingual headings, highlighted corrections. Filter by type and tag, search (original, correction, explanation, translation, tag), and "Show mastered". Each entry: ✓ Mastered / Unmark, Edit (tag, Chinese tag, explanation, translation; grammar tags stay in the fixed list), Delete (with confirmation).
- **Flashcards**: a simple shuffled pass over the filtered, non-mastered entries — no spaced-repetition scheduling. Front: ❌ original (grammar / expression) or the Chinese meaning (sentence). Space reveals the answer; then 1 Again (back to the end), 2 Got it, 3 Mastered.
- Every change is written to review.jsonl and review.md immediately; `ReviewStore.Changed` refreshes an open window, including after a Polish save.
- `mastered` is cleared automatically when the same mistake is made again on a later day.

## 5. Settings

Tray → Settings, saved to `settings.json` in Jolish's settings folder (`%APPDATA%\Jolish` on Windows):

- Model: drop-down of the models available to the account (with price tier); default = chosen by Copilot
- Hotkeys: translate (default `Ctrl+Alt+Q`) and ask (default `Ctrl+Alt+W`); they must differ
- Theme: System / Light / Dark (previews live; Cancel reverts)
- Review book folder
- Prompt templates (advanced; stored only when they differ from the built-in defaults)
- Start with Windows / Start at login (macOS LaunchAgent)
- API Server: on/off (default on), port (default `18000`), its own model (default chosen by Copilot), concurrency (default 4, 1–16; more requests queue), key (generated once on first start and kept; Copy / New key)

## 6. Technical design

Projects:

| Project | Target | Contents |
|---|---|---|
| `src/Jolish.Core` | `net10.0` (any OS) | Settings, prompts, language detection, word diff, review book (store, grouping, markdown, flashcard deck), polish checks, credit metering, Copilot access (`CopilotService`, `ChatSession`), review-repo sync, API server server. No UI and no OS APIs |
| `src/Jolish.Desktop` | `net10.0` (Windows + macOS) | The app: Avalonia UI, tray / menu-bar icon, SharpHook hotkeys, selection reading, start at login |
| `src/Jolish.Screenshots` | `net10.0` | Renders every window off screen into PNGs (see §9) |
| `tests/Jolish.Tests` | `net10.0` | Unit tests |

`Jolish.Core` references the Copilot SDK for its API only (`ExcludeAssets="build"`); the app references the package directly, so the package's build targets pick the Copilot runtime for the app's RuntimeIdentifier (a cross-publish from Windows to `osx-arm64` gets the macOS runtime).

| Module | Responsibility |
|---|---|
| `GlobalInput` | SharpHook global keyboard hook: matches the configured hotkeys (and suppresses them), tracks the mouse position, simulates Ctrl+C / ⌘C |
| `SelectionReader` | Reads the selection by simulating copy, then restores the clipboard's text |
| `LanguageDetector` | Chinese vs. English by CJK share in word-equivalents |
| `CopilotService` | One long-lived `CopilotClient` (`Mode = Empty`, in-process runtime, data in Jolish's own `copilot` folder, separate from the CLI's `~/.copilot`). A fresh session per request (system prompt `Replace`, `AvailableTools = []`), deleted afterwards, so tokens never accumulate. English → Chinese is streamed; Chinese → English and polishing use the SDK's structured output (`SendAndWaitAsync<T>`, strict JSON schema). The Ask window keeps one `ChatSession` per conversation and deletes it on New chat / close |
| `AskWindow` | Multi-turn Ask chat |
| `ReviewStore` / `ReviewBook` / `ReviewMarkdown` | Read/write `review.jsonl` (merge, edit, delete, mastered), shared grouping/filtering, regenerate `review.md` |
| `ReviewWindow` / `EditEntryWindow` / `ReviewDeck` | Built-in review book: browse, edit, flashcards |
| `PopupWindow` | Borderless popup, diff rendering, copy buttons |
| `ApiServer` / `OpenAiFormat` | OpenAI-compatible Chat Completions on `127.0.0.1` (`HttpListener`, in the BCL on every OS; no admin rights needed for a loopback prefix). Generic, not tied to any one caller: bearer key required (constant-time compare), open CORS so browser extensions can call it, `stream` via server-sent events, configurable concurrency (default 4; more requests queue), 1 MB request limit. System messages become the session's system prompt; a conversation is flattened into one prompt. A disconnected streaming client cancels the completion |
| `App` | Tray menu (Ask / Review / Open review.md / Settings / Pause / API Server status / Reconnect / Copy sign-in command / Exit), theme (`RequestedThemeVariant`; the palette lives in `ThemeDictionaries`, so `System` follows the OS live), single instance, API server lifecycle (restarted when its port, key or concurrency changes; its own `UsageMeter`) |
| `SettingsWindow` / `Toast` / `StartupRegistration` | Settings UI; notifications (Avalonia has no tray balloons); start at login (Windows `Run` registry key / macOS LaunchAgent) |

- UI colors are always referenced dynamically (`DynamicResource`, or `Ui.Res` in code) so a theme switch updates open windows. Fluent's own control colors are overridden only for fills and borders, to match the palette.
- Chinese text uses explicit font fallbacks (`FontManagerOptions.FontFallbacks`: PingFang SC, Microsoft YaHei UI); a comma-separated `FontFamily` isn't a per-character fallback chain in Avalonia, and the OS fallback on Windows can pick a Japanese font.
- App icon (exe, tray, windows, popup title) is JoJo as the Fluent Emoji "Cat" (Color style) from [microsoft/fluentui-emoji](https://github.com/microsoft/fluentui-emoji), MIT license (`src/Jolish.Desktop/Assets/fluentui-emoji-LICENSE.txt`), rendered once into `Assets/jolish.ico` (16–256 px) and `Assets/cat.png`; `Assets/jolish.icns` (macOS) is built from the `.ico`'s PNGs.
- Polish output is sanity-checked (`PolishCheck`): an empty or truncated rewrite (e.g. the model returning a placeholder like `x`) is retried once and then reported as an error; issues whose correction doesn't change anything are dropped. Other corrections (including factual ones such as a wrong date) are shown; the user unchecks whatever shouldn't go into the review book.
- Explanations keep common English technical terms in English.
- The log at `%LOCALAPPDATA%\Jolish\jolish.log` records errors only — **never the selected text, API server requests or model output**.

## 7. Out of MVP scope

- A dedicated phone app — read `review.md` in the private `jolish-data` repo with the GitHub mobile app instead
- Replacing the original text, a floating icon on selection, OCR, cloud hosting

## 8. Windows + macOS

Goal: one codebase for Windows and macOS. Done in steps; the original WPF app (Windows only) kept working until the new one reached parity.

1. ✅ **Extract `Jolish.Core`** — platform-independent code in its own `net10.0` project. No behavior change.
2. ✅ **Avalonia UI** — `src/Jolish.Desktop` (Avalonia 12: cross-platform XAML, Fluent theme with light/dark via theme-variant resources, tray / menu-bar icon). **SharpHook** (MIT; bundles a libuiohook fork, LGPL v3) provides the global hotkey and simulated copy on both Windows and macOS — chosen over native APIs per platform to keep one code path. Note: it is a low-level keyboard hook (it sees every key press; Jolish only matches its hotkeys), which corporate endpoint security may flag.
   - 2a. Skeleton: tray menu, Settings, Ask (with credits), theme switching, Copilot connection, review-book sync, start at login (Windows registry / macOS LaunchAgent).
   - 2b. SharpHook hotkeys (matching hotkeys are suppressed so other apps don't receive them) + reading the selection by simulated Ctrl+C / ⌘C (only the clipboard's text is restored; no UI Automation path) + the translate/polish popup.
   - 2c. Review window, entry editing, flashcards (opened from the tray menu).
   - 2d. Packaging: `build-win.cmd` (Windows: `publish-win\`, win-x64 only) and `build-mac.sh` (run on a Mac: self-contained publish into `publish-mac/Jolish.app` with `Info.plist` `LSUIElement` = menu-bar only, ad-hoc `codesign`) only build; `start-win.cmd` / `start-mac.sh` stop the running Jolish, call the build script and start it.
3. ✅ **Retired the WPF app** after a side-by-side screenshot comparison. Lost with it on Windows: hotkey-conflict detection (`RegisterHotKey`) and reading the selection through UI Automation without touching the clipboard.
4. **macOS checks** (needs testing on a Mac): menu-bar icon, SharpHook with the Accessibility / Input Monitoring permission, popup position (hook mouse coordinates vs. display scaling), start at login (LaunchAgent), sign-in under `COPILOT_HOME`.
   - Personal use needs no Apple signing (ad hoc is enough when built on the same Mac); distributing to others needs a Developer ID, signing and notarization.

Not chosen: a separate Swift app (the Copilot SDK has no Swift version, and every feature would be built twice); a Shortcuts + command-line tool (cheap, but loses the popup, diff, review selection and Review window).

## 9. Development and running

- Toolchain: .NET SDK 10 or later (on Windows, the one installed with Visual Studio works); all projects target `net10.0`.
- Build: `dotnet build`
- Test: `dotnet test`
- Run: `dotnet run --project src\Jolish.Desktop` (or `start-win.cmd` / `start-mac.sh`)
- Screenshots: `dotnet run --project src\Jolish.Screenshots [-- --no-ai] [--out DIR]` renders every window in Light and Dark with Avalonia.Headless (Skia, 2× scale, no OS title bar) into `screenshots\`: a seeded review book in a temp folder, the user's settings (never saved), and real Copilot calls for the Popup and Ask windows unless `--no-ai`. Works without touching the screen, so it can run while you use the machine. `gen-screenshots-win.cmd` / `gen-screenshots-mac.sh` run it into `screenshots-win\` / `screenshots-mac/`; CI runs both with `--no-ai` and uploads them as artifacts.
- **Sign-in prerequisite**: Jolish uses the SDK's `Empty` mode, which disables the system keychain (`COPILOT_DISABLE_KEYTAR=1`) and keeps credentials under Jolish's own `COPILOT_HOME` (`%LOCALAPPDATA%\Jolish\copilot` on Windows). A regular `copilot login` (stored in the system keychain, e.g. Windows Credential Manager) is therefore **not visible** to Jolish. Sign in once from your own terminal (tray menu → "Copy sign-in command" copies the right command for the OS). On Windows:

  ```powershell
  $env:COPILOT_HOME="$env:LOCALAPPDATA\Jolish\copilot"; $env:COPILOT_DISABLE_KEYTAR="1"; copilot login
  ```

  Trade-off: full isolation from the CLI's sign-in and history, at the cost of the token being stored as a file in that folder instead of the keychain. Only the current user can access the folder; don't sync or copy it elsewhere.
