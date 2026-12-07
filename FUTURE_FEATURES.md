# Future features

Ideas planned for later. Most involve Streamer.bot changes alongside the mod.

## Requests display
- Show the requested tracks still waiting in-game: a UI list, just a count, or both.
- Possibly a movable, transparent window (ZeepSettings UI).

## Advanced channel reward settings
- Per-reward config/settings sent from Streamer.bot with the request, e.g. whether a pack's tracks are picked at random or in order.
- More channel redeems with their own limits, e.g. a cap on a track's author time, so long tracks need a separate, more expensive redeem.
- The mod already accepts a per-request `randomPack` override (`queueWorkshopItem` / `addWorkshopItem`); it only needs reading from the Streamer.bot message.

## Mod-driven Streamer.bot queue
- Have the Streamer.bot side auto-advance its queue once a requested item is completed.
- Likely better to move that handling into the mod, so the mod stays authoritative and configurable and Streamer.bot is only a relay between Twitch and the mod.

## Pick a specific track from a map pack
- Let a viewer request one track out of a pack instead of the whole pack (likely via a GraphQL query).

## Request a map by name / author
- Request without a workshop link, searching by track name or author.

## Persistent request queue
- Keep the request queue across game restarts. Restoring it also needs the levels re-added to the playlist (or dropped if they are gone).
