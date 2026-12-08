<?php
/**
 * Workshop2Playlist backend configuration.
 *
 * Copy this file to config.php (same folder as index.php) and fill in the values.
 * config.php is gitignored and must never be committed.
 */

return [
    // Directory the handler writes to (cache, SteamCMD downloads, logs).
    // Keep it outside the web root. Must be writable by the PHP user.
    'private_path'  => '/path/outside/webroot/private/workshop2playlist',

    // Full path to the steamcmd executable. Leave null to search the usual
    // install locations and then PATH.
    'steamcmd_path' => null,

    // Sent as the X-Client header to the ZeepCentraal GraphQL API.
    'graphql_client' => 'workshop2playlist',

    // Show PHP errors in responses. Leave false on a live server; errors are always logged.
    'debug' => false,

    // Allow "&source=steamcmd" to skip GraphQL and the cache, to exercise the fallback.
    // Leave false on a live server so callers can't force SteamCMD runs.
    'allow_force_source' => false,
];
