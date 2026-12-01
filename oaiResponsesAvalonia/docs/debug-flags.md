# Debug command-line flags

The application supports command-line flags that temporarily disable selected capabilities for the current run. They do not change the saved Proton Drive Sync preference in `settings.json`.

## Flags

| Flag | OpenAI requests | Conversation database | Proton Drive Sync |
|---|---|---|---|
| `--no-sync` | Allowed | Enabled | Disabled, regardless of the setting in `settings.json` |
| `--offline` | Disabled | Not initialized or opened | Disabled |
| `--no-logs` | Allowed; each request is standalone | Not initialized or opened; request history is not read or written | Follows `settings.json`, but syncs regular files and folders only; database snapshot sync is skipped |

### `--no-sync`

Use this to run and test the application without Proton Drive Sync. The local database and OpenAI requests remain available, and the saved sync preference is left unchanged. This is useful when testing other functionality without pulling or pushing data.

### `--offline`

Use this for a run with no OpenAI requests, Proton Drive Sync, or conversation database access. Database initialization is skipped, and network-dependent actions are unavailable. Local, offline features remain available where they do not require those capabilities.

### `--no-logs`

Use this to test OpenAI requests without using the local conversation database. Each request is sent with only the current prompt and its attachments; previous requests are not included in context, and the exchange is not saved as conversation history. Requests remain independent rather than forming a multi-turn conversation.

Proton Drive Sync can remain enabled according to `settings.json`, but this mode syncs regular files and folders only. It does not pull or push the database snapshot. The flag concerns local application history; it cannot control any retention or logging performed by the API provider. Saving attachments or generated images as ordinary files is separate from conversation-history logging.

## Combining flags

Flags can be combined. For example, `--no-logs --no-sync` allows standalone OpenAI requests without database access and also disables Proton Drive Sync.

`--offline` is the strictest mode: it disables OpenAI requests, sync, and database access even if other flags are also supplied. The saved sync preference is not modified by any of these flags.

## Examples

Pass flags after `--` when using `dotnet run`:

```bash
dotnet run --project oaiResponsesAvalonia/oaiResponsesAvalonia.csproj -- --no-sync
dotnet run --project oaiResponsesAvalonia/oaiResponsesAvalonia.csproj -- --offline
dotnet run --project oaiResponsesAvalonia/oaiResponsesAvalonia.csproj -- --no-logs
dotnet run --project oaiResponsesAvalonia/oaiResponsesAvalonia.csproj -- --no-logs --no-sync
```

When launching a published application, pass the same flag or flags as command-line arguments to the executable.
