# Media, device discovery and history

## Play something on a named speaker

For “play some music on the study speaker”, follow these steps.

1. Resolve the name with `ha_find_devices`. Set `domain` to `media_player` and check for tied matches or multiple entities on the same device. Keep the requested speaker as `entityId`.
2. Check `ha_media_capabilities` for playback, mute, low volume and group membership. Pick a track with `ha_random_media`, or use `ha_search_media` for a named song, artist, album, playlist or filename.
3. Pass the returned `mediaRef` and the same `entityId` to `ha_play_media`. Keep the same MCP session. References expire after ten minutes, a session change, eviction or a server restart.
4. Check the returned status before reporting success. Home Assistant can confirm playback state without confirming that anyone heard audio.

For “resume”, use `ha_media_play`. For “pause”, use `ha_media_pause`. Only toggle when the user asks for a toggle.

### Libraries and queues

`ha_browse_media` lists folders and playable items. Pass a folder's reference as `folderRef`. Search uses the player’s search feature or scans up to 24 folders and 4,000 items within 15 seconds. A partial result covers only the items scanned. Random picks use that same pool.

If the target cannot browse, supply a different allowed player as `libraryEntityId`. Only `media-source://` items transfer between players. The target still needs to support the format. Set `HomeAssistant:EnableMediaLibrary` to false to disable browsing, search, random picks and reference playback.

Use `ha_media_seek`, `ha_media_mute`, `ha_media_shuffle`, `ha_media_repeat`, `ha_media_group` and `ha_media_clear_queue` when supported. Play a playlist with `ha_play_media`. Its `enqueue` options are `play`, `next`, `add` and `replace`. Known content IDs and types still work. Only `extra` and `metadata` may appear in `extraJson`.

Media commands now return a status instead of raw service results. `confirmed` means Home Assistant reported the expected change. `already_set` means no call was needed. With `accepted` or `unconfirmed`, check the player before retrying. `unsupported` and `unavailable` skip the command.

## Preferences and announcements

Add settings under `HomeAssistant` in the local configuration. Leave out settings you don't need.

```json
{
  "DeviceAliases": { "Desk speaker": "media_player.study" },
  "PreferredPlayers": { "Study": "media_player.study", "default": "media_player.lounge" },
  "AnnouncementTtsEntity": "tts.local"
}
```

A named device takes priority over a preference. Registry access adds area names and aliases. `ha_set_power` checks the resulting state of a light, switch or fan. `ha_device_diagnostics` shows update times and audio issues.

`ha_announce` sends speech to up to 12 explicit speakers. Use an existing TTS entity. Set `AnnouncementVoice` to the voice name your TTS integration supports. Native announcement mode leaves playback restoration to the player. Other busy players are skipped unless you set `interrupt`, which can replace the current track. A local chime uses `chimeSeconds` for the delay before speech. Temporary volume restoration runs after playback ends or `holdSeconds` elapses. It skips a level that someone has changed.

## History and attribution

Use `ha_state_timeline` for a compact, newest-first report. Each page includes the final state. Pass `nextOffset` as `offset` and keep fixed start and end times for stable paging. `ha_history` keeps its array response within the configured cap. Above the cap it returns the newest rows in `series` with `truncated` set. Narrow the period to recover older rows. `ha_logbook` and `ha_list_media_players` accept an optional page limit.

- `ha_state_at_time` accepts a timestamp or a local time such as `yesterday at 8pm`. For ranges use `yesterday`, `last weekend`, `overnight` (22:00 to 07:00), `last 6 hours`, an ISO date or `start..end`. The connector reads Home Assistant's time zone from its configuration. Include a UTC offset for ambiguous local times.
- `ha_last_state_change`, `ha_state_count`, `ha_state_duration` and `ha_compare_history` support a scalar `attribute` such as `volume_level`. The starting value contributes to duration and does not count as a transition. Missing or capped history can leave totals incomplete.
- `ha_state_statistics` calculates a time-weighted mean over recorded numeric intervals. Raw queries cover up to 32 days. For longer ranges or empty state history, auto mode requests complete hourly recorder means for up to 366 days. Availability depends on recorder retention and sensor support.
- `ha_device_availability` separates unavailable, unknown and missing time. `ha_state_cause` reports logbook context when available. `ha_related_events` shows nearby activity. `ha_related_automations` lists configured relationships. Neither proximity nor a configured relationship proves what caused a change.
