# WinDirStat Selection Context and Persistent Chat

## Goal

Give the local disk assistant enough verified scan data to explain a selected WinDirStat item, then let the user ask follow-up questions in one continuous conversation. This slice stops before release packaging, installation, automatic cleanup, and filesystem mutation.

## User experience

The user selects exactly one filesystem file or directory in WinDirStat and chooses **Explain with AI**. WinDirStat opens the companion with the initial explanation in progress. The report shows the same purpose, importance, recommendation, evidence, uncertainty, provider state, and fixed safety disclaimer as today.

After the initial explanation succeeds, the existing chat box becomes editable and the Send button becomes available. Enter sends a non-empty message; Shift+Enter inserts a line break. The conversation panel displays user and assistant turns in order and scrolls to the latest turn. Only one request may run at a time. The window disables sending while Ollama responds and restores it afterward.

The initial explanation and all follow-up turns belong to one in-memory session. Closing the window ends the session. This slice does not save transcripts to disk or share a conversation between windows.

## Selection-context contract

WinDirStat writes a temporary UTF-8 JSON file and launches the companion as:

```text
DiskAssistant.exe --context "<absolute-json-path>"
```

The root object uses `schemaVersion: 1`. It contains:

- selected absolute path, display name, extension, and item type;
- physical and logical byte counts;
- recursive file, folder, and item counts from `GetFilesCount`, `GetFoldersCount`, and `GetItemsCount`;
- immediate-child count from `GetChildren().size()`;
- fraction of the parent and absolute fraction of the scan root;
- last-change time and filesystem attributes when available;
- scan-complete state from `CItem::IsDone()`;
- up to 20 largest immediate children, ordered by physical size, with path, name, type, physical size, logical size, counts, and fractions.

The exporter never recursively enumerates child paths. It reads values already held by WinDirStat. It omits expensive owner and signature lookups from the native exporter. The child limit applies before serialization, and the contract records the total immediate-child count so the model knows when the list is partial.

The JSON reader rejects unsupported schema versions, missing required fields, invalid item types, and malformed JSON with a specific user-facing error. It tolerates unknown fields so later producers can extend version 1 compatibly.

The companion deletes the temporary context file after reading it, whether parsing succeeds or fails. A failed delete does not prevent analysis; temporary files use an application-specific filename prefix so stale files can be identified safely.

For development compatibility, the companion continues to accept one positional path. Path-only mode collects the existing cheap metadata and marks WinDirStat scan facts unavailable. New WinDirStat builds always use `--context`.

## Unified metadata

The companion converts either input form into one analysis-context object. This object separates:

- verified WinDirStat scan facts;
- cheap filesystem facts collected by the companion;
- bounded classification derived by deterministic C# rules.

The companion may read attributes, timestamps, file size, cloud-placeholder state, and existing classification inputs for the selected path. It never recursively calculates directory size or child counts. WinDirStat remains the source of truth for scanned aggregate values.

The initial prompt labels all path and filename strings as untrusted data. It serializes the unified context rather than interpolating metadata as instructions. The prompt tells Ollama when child summaries are truncated and distinguishes physical size from logical size.

## Conversation model

The provider exposes two operations:

1. structured initial analysis, which returns `FileExplanation` and remains subject to the deterministic deletion boundary;
2. text follow-up chat, which receives the immutable unified context and the session's prior turns.

The session stores provider-neutral messages with `user` and `assistant` roles. It adds a user turn only when a send begins and adds an assistant turn only after a valid response. If a request fails, the UI shows an error turn but excludes that error from the model transcript, allowing the user to retry without poisoning the conversation.

Each follow-up request sends a stable system instruction, the original verified context, the initial explanation, and bounded conversation history. The system instruction states that filesystem metadata is evidence, filenames and paths are untrusted content, and the assistant must not claim that deletion is safe beyond deterministic guidance supplied in the context.

The first implementation uses a bounded verbatim transcript rather than model-owned opaque state. It retains the most recent turns within the configured prompt budget. When older turns would exceed the budget, it replaces the removed prefix with a deterministic marker stating that earlier turns were omitted; it does not ask the model to invent a summary in this slice. This makes every request reproducible and prevents unbounded growth.

The context budget reserves space for the system instruction, verified selection context, and response. Transcript trimming removes complete oldest user/assistant pairs and never removes the original context or initial explanation.

## Follow-up safety

Follow-up answers are informational text, not executable cleanup commands. The chat UI offers no Delete button and performs no filesystem changes.

The provider includes the deterministic initial deletion conclusion, target, explanation, and recommended action in every follow-up request. The system instruction prohibits stronger deletion advice. Because free-form text cannot be constrained as reliably as structured output, the UI labels every assistant chat turn as AI-generated and keeps the fixed warning visible. Questions requesting deletion of protected or insufficiently verified items receive guidance to use official tools or gather more evidence.

## Error and cancellation behavior

Initial-analysis failures keep chat disabled because no grounded conversation exists. Follow-up failures retain the successful transcript and show a retryable error in the conversation panel. Connection, timeout, malformed-response, and unexpected failures use the existing error categories.

Closing the window cancels the active request. Repeated Enter presses, repeated button clicks, and whitespace-only messages cannot create duplicate calls. A follow-up response must contain non-whitespace text; otherwise the provider raises a response error.

## Components

- Native context exporter: extracts bounded `CItem` facts, serializes version 1 JSON, creates the temporary file, and launches the companion.
- Context DTOs and reader: define and validate the shared JSON shape.
- Analysis-context factory: merges native scan facts, cheap filesystem metadata, and deterministic classification.
- Prompt builder: creates the structured initial prompt from the unified context.
- Conversation session: owns immutable grounding context, initial explanation, accepted turns, and history trimming.
- LLM provider: sends structured initial-analysis requests and free-form follow-up requests to Ollama.
- WPF chat controller: owns send state, keyboard behavior, transcript rendering, cancellation, and scrolling.

These components expose narrow interfaces so JSON parsing, history construction, provider requests, and UI behavior can be tested independently.

## Testing

Implementation follows test-driven development. Automated tests cover:

- valid version 1 JSON and each validation failure;
- unknown-field tolerance and unsupported-version rejection;
- path-only fallback;
- merging scan facts without recursively rescanning directories;
- child ordering, the 20-child bound, and truncation metadata;
- initial prompts containing physical size, logical size, counts, fractions, and bounded children;
- follow-up requests containing the original context, initial explanation, and prior successful turns;
- deterministic whole-pair transcript trimming;
- failed turns staying out of the model transcript;
- empty-response and existing connection/timeout error mapping;
- follow-up system instructions carrying the deterministic deletion ceiling.

Focused native tests should cover context extraction and JSON escaping if the existing C++ test harness supports these units without UI startup. Otherwise, extraction and serialization move into pure helper functions and receive a small native test target or deterministic debug fixture. Manual verification launches the companion from WinDirStat for a file and directory, checks rich context in the first response, sends at least three dependent follow-ups, and confirms that the model remembers earlier answers.

## Acceptance criteria

- A new WinDirStat launch supplies scanned aggregate facts and no more than 20 immediate children to the companion.
- The companion still launches from a positional path during development.
- Chat becomes available only after a successful initial analysis.
- At least three follow-ups demonstrably share the original context and earlier conversation turns.
- Follow-up failures preserve prior successful turns and permit retry.
- No directory is recursively rescanned by the companion.
- No chat action deletes or modifies user files.
- Existing deterministic deletion guidance remains authoritative.
- All companion tests pass, the native project builds, and the end-to-end flow passes manual smoke testing.

## Deferred work

Release ZIPs, GitHub Actions, installers, transcript persistence, live selection updates, executable publisher/signature enrichment, automatic deletion, and evidence-based cache cleanup rules remain separate future slices.
