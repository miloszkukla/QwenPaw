# Run usage and daily reports

`RunInfo.UsageSlices` holds the full usage snapshot for one run. Each `UsageSlice` has a provider ID, model, purpose, non-overlapping token counters and an optional timestamp. Use the actual provider and model that incurred each charge, including a failed primary attempt before fallback. Give a separate Scroll call its own purpose and model. Keep a slice per request when a run may span reporting dates.

`SaveRun` stores the complete snapshot atomically inside the run payload. Subsequent saves replace the snapshot. Include previously recorded slices when adding new ones. Set `Usage` to the sum of all slices or leave it null for the store to derive. Negative counters, invalid slices, inconsistent totals and integer overflow are rejected. Saving only a status change preserves existing attribution. Completed records are immutable and identical saves are idempotent.

Legacy records with no slices retain their stored provider, model and counters. Reports use the purpose `chat` and the run start for these records. A missing slice timestamp also falls back to the run start. A run with no reported usage still counts once with zero tokens. A legacy aggregate cannot reveal which other providers or background activities contributed to it.

`store.Usage(agentId)` groups by provider and model across purposes. `store.UsageReport(new UsageFilter(...))` returns the total, `Rows` grouped by provider, model and purpose, and `Daily` grouped by calendar date and the same dimensions. Filters for agent, chat, provider, model, purpose, start and end dates intersect. Dates include both endpoints in the selected `TimeZoneInfo`, defaulting to UTC.

Each group counts distinct runs. A single fallback run can appear in more than one group or day. Use `report.Runs` for the overall distinct count. Report counters are 64-bit. `TotalTokens` adds input and output once. Cached tokens are shown separately.

Archived chats remain in reports. Branches copy conversation history without copying usage. Deleting a chat deletes its runs and their slices. Backups and restores include both legacy and attributed records without a database migration.
