<?php
/**
 * Zeepkist Workshop -> Playlist level lookup
 *
 * Request:  ?workshopUrl=<link>, where the link is a Steam Workshop item or a zeepki.st level
 *           (https://zeepki.st/level/<xxHash>), or
 *           ?search=<text> to find one track by name, "<name> by <author>" or "by <author>"
 *           (see searchLevels() for the matching rules).
 *
 * Primary source: ZeepCentraal GraphQL API (https://graphql.zeepki.st)
 * Fallback:       SteamCMD download + .zeeplevel parsing (Steam links only)
 *
 * Response: { status, code, levels: [ {UID, WorkshopID, Name, Author, AuthorTime, CreatedAt, Hash}, ... ], source }
 * where source is "graphql" or "steamcmd", with "-cache" appended when served from cache.
 * AuthorTime is the author medal time in seconds, CreatedAt the workshop upload time (ISO 8601)
 * and Hash the level's zeepki.st id. When only SteamCMD knew the level, CreatedAt and Hash are
 * null and AuthorTime comes from the level file (null when the level wasn't validated).
 * Errors:   { status: "error", code, reason, message }, reason being "invalid", "tooShort" (a
 *           search under the minimum length), "notFound", "ambiguous" (a search matched several
 *           tracks; adds "matches" and "examples") or "error".
 *
 * Server-specific settings live in config.php next to this file (see config.example.php).
 *
 * Data from ZeepCentraal - Powered by ZeepCentraal (https://zeepki.st)
 */

ini_set('display_errors', '0');
ini_set('log_errors', '1');
error_reporting(E_ALL);

// ---------------------------------------------------------------------------
// Configuration
// ---------------------------------------------------------------------------

$configFile = __DIR__ . '/config.php';
$config     = is_file($configFile) ? require $configFile : null;
if (! is_array($config) || empty($config['private_path']) || ! is_string($config['private_path'])) {
    error_log('workshop2playlist: config.php is missing or has no private_path; copy config.example.php to config.php');
    http_response_code(500);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['status' => 'error', 'code' => 500, 'message' => 'Server is not configured']);
    exit;
}

if (! empty($config['debug'])) {
    ini_set('display_errors', '1');
}

const APP_ID           = 1440670;
const GRAPHQL_ENDPOINT = 'https://graphql.zeepki.st';
const GRAPHQL_TIMEOUT  = 10;   // seconds
const GRAPHQL_PAGE     = 1000; // API max per page
const CACHE_TTL        = 300;  // seconds; API guide suggests 5 minutes for levels
const STEAMCMD_TIMEOUT = 120;  // seconds, per attempt (also capped by REQUEST_BUDGET)
const MAX_ATTEMPTS     = 3;

// Total time a request may take. The mod's HTTP client times out at 60s, so answer
// (even with a "busy" error) before then rather than working for nobody.
const REQUEST_BUDGET   = 55;   // seconds

class ServerBusyException extends RuntimeException {}

function secondsLeft(): float
{
    $start = $_SERVER['REQUEST_TIME_FLOAT'] ?? microtime(true);
    return REQUEST_BUDGET - (microtime(true) - $start);
}

// When true, "&source=steamcmd" skips GraphQL and the cache to exercise the fallback.
define('ALLOW_FORCE_SOURCE', ! empty($config['allow_force_source']));
define('GRAPHQL_CLIENT', (string) ($config['graphql_client'] ?? 'workshop2playlist'));
define('STEAMCMD_PATH', isset($config['steamcmd_path']) ? (string) $config['steamcmd_path'] : '');

// Everything this handler writes lives under the configured private path
$privatePath  = rtrim($config['private_path'], '/\\');
$cachePath    = $privatePath . '/cache';
$downloadPath = $privatePath . '/steam_downloads/';
$logPath      = $privatePath . '/logs';

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

function getSteamWorkshopId(string $url)
{
    $pattern = '#^https?://steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/.*[?&]id=(\d{1,20})#';
    return preg_match($pattern, $url, $m) ? $m[1] : false;
}

/**
 * The zeepki.st level id (xxHash, upper case) from a https://zeepki.st/level/<id> link, or false.
 */
function getZeepkistLevelHash(string $url)
{
    $pattern = '#^https?://(?:www\.)?zeepki\.st/level/([0-9A-Fa-f]{32})(?:[/?\#].*)?$#';
    return preg_match($pattern, $url, $m) ? strtoupper($m[1]) : false;
}

/** Errors carry a reason code the mod passes on to Streamer.bot (refund wording). */
function sendError(string $message, int $statusCode, string $reason = 'error'): void
{
    sendJson('error', $message, $statusCode, null, $reason);
}

function sendJson(string $status, $data, int $statusCode, ?string $source = null, string $reason = 'error', array $extra = []): void
{
    http_response_code($statusCode);
    header('Content-Type: application/json; charset=utf-8');

    $out = ['status' => $status, 'code' => $statusCode];
    if ($status === 'error') {
        $out['reason']  = $reason;
        $out['message'] = $data;
        $out += $extra;
    } else {
        $out['levels'] = $data;
    }
    if ($source !== null) {
        $out['source'] = $source;
    }

    // Level names and authors come from user files and may not be valid UTF-8
    $json = json_encode($out, JSON_INVALID_UTF8_SUBSTITUTE);
    if ($json === false) {
        writeLog('[ERROR] Could not encode response: ' . json_last_error_msg());
        http_response_code(500);
        $json = json_encode(['status' => 'error', 'code' => 500, 'message' => 'Could not encode response']);
    }
    echo $json;
}

function writeLog(string $message): void
{
    global $logPath;
    if (! is_dir($logPath)) {
        @mkdir($logPath, 0750, true);
    }
    // Callers pass user input through oneLine() so it cannot forge log entries
    $entry = '[' . date('Y-m-d H:i:s') . '] ' . $message . PHP_EOL;
    @file_put_contents($logPath . '/log_' . date('Y-m-d') . '.log', $entry, FILE_APPEND | LOCK_EX);
}

function oneLine(string $s): string
{
    return str_replace(["\r", "\n"], ' ', $s);
}

// ---------------------------------------------------------------------------
// Cache (only successful results are stored)
// ---------------------------------------------------------------------------

// The key is a workshop id, or "level-<hash>" for a zeepki.st level.
function cacheGet(string $key): ?array
{
    global $cachePath;
    $file = "$cachePath/$key.json";
    if (! is_file($file) || filemtime($file) < time() - CACHE_TTL) {
        return null;
    }
    $data = json_decode((string) file_get_contents($file), true);
    return is_array($data) ? $data : null;
}

function cachePut(string $key, array $payload): void
{
    global $cachePath;
    if (! is_dir($cachePath)) {
        @mkdir($cachePath, 0750, true);
    }
    $json = json_encode($payload, JSON_INVALID_UTF8_SUBSTITUTE);
    if ($json === false) {
        writeLog("[WARN] Not caching $key: " . json_last_error_msg());
        return;
    }
    @file_put_contents("$cachePath/$key.json", $json, LOCK_EX);
}

// ---------------------------------------------------------------------------
// Source 1: ZeepCentraal GraphQL
// ---------------------------------------------------------------------------

const QUERY_LEVELS_BY_WORKSHOP = <<<'GQL'
query Workshop2Playlist_LevelsByWorkshopId($workshopId: BigInt!, $first: Int!, $after: Cursor) {
  levelItems(
    first: $first
    after: $after
    condition: { workshopId: $workshopId, deleted: false }
    orderBy: [NAME_ASC, ID_ASC]
  ) {
    nodes {
      name
      fileUid
      fileAuthor
      validationTimeAuthor
      createdAt
      level {
        xxHash
      }
    }
    pageInfo {
      endCursor
      hasNextPage
    }
  }
}
GQL;

// Every non-deleted workshop item holding the level, with how many levels each item has, so
// the smallest download can be picked.
const QUERY_LEVEL_BY_HASH = <<<'GQL'
query Workshop2Playlist_LevelByHash($hash: String!) {
  levels(condition: { xxHash: $hash }, first: 1) {
    nodes {
      xxHash
      levelItems(condition: { deleted: false }, first: 100) {
        nodes {
          name
          fileUid
          fileAuthor
          workshopId
          validationTimeAuthor
          createdAt
          workshop {
            levelItems(condition: { deleted: false }) {
              totalCount
            }
          }
        }
      }
    }
  }
}
GQL;

/**
 * POST one GraphQL request. Returns decoded "data" or throws.
 * Retries 429 / 5xx with backoff (honours Retry-After); does not retry 4xx client errors.
 */
function graphqlRequest(string $operationName, string $query, array $variables): array
{
    $body = json_encode([
        'operationName' => $operationName,
        'query'         => $query,
        'variables'     => $variables,
    ]);

    for ($attempt = 1; $attempt <= MAX_ATTEMPTS; $attempt++) {
        // Every page and retry shares the request budget; leave ~3s to respond
        $timeout = (int) min(GRAPHQL_TIMEOUT, floor(secondsLeft() - 3));
        if ($timeout < 1) {
            throw new RuntimeException('Request budget used up before GraphQL call');
        }

        $ch = curl_init(GRAPHQL_ENDPOINT);
        $retryAfter = null;
        curl_setopt_array($ch, [
            CURLOPT_POST           => true,
            CURLOPT_POSTFIELDS     => $body,
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_CONNECTTIMEOUT => min(5, $timeout),
            CURLOPT_TIMEOUT        => $timeout,
            CURLOPT_HTTPHEADER     => [
                'Content-Type: application/json',
                'Accept: application/json',
                'X-Client: ' . GRAPHQL_CLIENT,
            ],
            CURLOPT_HEADERFUNCTION => function ($ch, $header) use (&$retryAfter) {
                if (stripos($header, 'Retry-After:') === 0) {
                    $retryAfter = (int) trim(substr($header, 12));
                }
                return strlen($header);
            },
        ]);

        $raw    = curl_exec($ch);
        $status = (int) curl_getinfo($ch, CURLINFO_HTTP_CODE);
        $err    = curl_error($ch);
        curl_close($ch);

        $transient = $raw === false || $status === 429 || $status >= 500;
        if ($transient) {
            writeLog("[WARN] GraphQL attempt $attempt/" . MAX_ATTEMPTS . " failed (HTTP $status) $err");
            // Keep ~35s of the request budget for the SteamCMD fallback
            if ($attempt < MAX_ATTEMPTS && secondsLeft() > 35 + GRAPHQL_TIMEOUT) {
                $delay = $retryAfter ?: (2 ** ($attempt - 1));
                usleep((int) (min($delay, 10) * 1e6) + random_int(0, 250000));
                continue;
            }
            throw new RuntimeException("GraphQL unavailable (HTTP $status)");
        }

        $json = json_decode((string) $raw, true);
        if (! is_array($json)) {
            throw new RuntimeException("GraphQL returned invalid JSON (HTTP $status)");
        }
        if (! empty($json['errors'])) {
            $msg = $json['errors'][0]['message'] ?? 'unknown error';
            throw new RuntimeException("GraphQL error (HTTP $status): $msg");
        }
        if ($status !== 200 || ! isset($json['data'])) {
            throw new RuntimeException("GraphQL unexpected response (HTTP $status)");
        }
        return $json['data'];
    }

    throw new RuntimeException('GraphQL unreachable');
}

/** Returns level list (possibly empty if ZeepCentraal doesn't know the item). Throws on API failure. */
function fetchLevelsFromGraphql(string $workshopId): array
{
    $levels = [];
    $after  = null;

    do {
        $data = graphqlRequest('Workshop2Playlist_LevelsByWorkshopId', QUERY_LEVELS_BY_WORKSHOP, [
            'workshopId' => $workshopId, // BigInt is sent as a string
            'first'      => GRAPHQL_PAGE,
            'after'      => $after,
        ]);

        $conn = $data['levelItems'] ?? null;
        if (! is_array($conn)) {
            throw new RuntimeException('GraphQL response missing levelItems');
        }

        foreach ($conn['nodes'] as $node) {
            if (empty($node['fileUid'])) {
                continue;
            }
            $levels[] = levelFromNode($node, $workshopId);
        }

        $after = $conn['pageInfo']['hasNextPage'] ? $conn['pageInfo']['endCursor'] : null;
    } while ($after !== null);

    return $levels;
}

/** One level entry of the response, from a GraphQL levelItem node. */
function levelFromNode(array $node, string $workshopId): array
{
    $authorTime = $node['validationTimeAuthor'] ?? null;
    return [
        'UID'        => $node['fileUid'],
        'WorkshopID' => $workshopId,
        'Name'       => $node['name'],
        'Author'     => ($node['fileAuthor'] ?? '') !== '' ? $node['fileAuthor'] : 'Unknown',
        'AuthorTime' => is_numeric($authorTime) && $authorTime > 0 ? (float) $authorTime : null,
        'CreatedAt'  => $node['createdAt'] ?? null,
        'Hash'       => $node['level']['xxHash'] ?? null,
    ];
}

/**
 * The level behind a zeepki.st link, as a one-entry list (empty if ZeepCentraal doesn't know it).
 * A level uploaded in several workshop items is taken from the item with the fewest levels, so
 * the game downloads as little as possible (usually the single upload rather than a pack); the
 * oldest upload wins a tie. Throws on API failure.
 */
function fetchLevelByHash(string $hash): array
{
    $data  = graphqlRequest('Workshop2Playlist_LevelByHash', QUERY_LEVEL_BY_HASH, ['hash' => $hash]);
    $level = $data['levels']['nodes'][0] ?? null;
    if (! is_array($level)) {
        return [];
    }

    $best = null;
    foreach ($level['levelItems']['nodes'] ?? [] as $node) {
        if (empty($node['fileUid']) || empty($node['workshopId'])) {
            continue;
        }
        $node['level'] = ['xxHash' => $level['xxHash'] ?? $hash];
        $size = (int) ($node['workshop']['levelItems']['totalCount'] ?? PHP_INT_MAX);
        $node['_size'] = $size > 0 ? $size : PHP_INT_MAX;
        if ($best === null
            || $node['_size'] < $best['_size']
            || ($node['_size'] === $best['_size'] && strcmp((string) ($node['createdAt'] ?? ''), (string) ($best['createdAt'] ?? '')) < 0)) {
            $best = $node;
        }
    }
    return $best === null ? [] : [levelFromNode($best, (string) $best['workshopId'])];
}

/** Handles a zeepki.st link: GraphQL only, as there is no workshop id to fall back on. */
function handleLevelHash(string $hash): void
{
    $cacheKey = "level-$hash";
    if ($cached = cacheGet($cacheKey)) {
        sendJson('success', $cached['levels'], 200, $cached['source'] . '-cache');
        return;
    }
    try {
        $levels = fetchLevelByHash($hash);
    } catch (Throwable $e) {
        writeLog("[ERROR] GraphQL lookup failed for level $hash: " . $e->getMessage());
        sendError('Could not look up this zeepki.st level, please try again later', 502);
        return;
    }
    if (! $levels) {
        writeLog("[INFO] ZeepCentraal has no level $hash");
        sendError('No level found for this zeepki.st link', 404, 'notFound');
        return;
    }
    cachePut($cacheKey, ['source' => 'graphql', 'levels' => $levels]);
    writeLog("[INFO] Returned level $hash (workshop {$levels[0]['WorkshopID']}) via graphql");
    sendJson('success', $levels, 200, 'graphql');
}

// ---------------------------------------------------------------------------
// Search by name or author
// ---------------------------------------------------------------------------

const SEARCH_MIN_LENGTH = 3;   // characters, for the name and for the author
const SEARCH_MAX_LENGTH = 100;
const SEARCH_PAGE       = 50;  // level items looked at per request
const SEARCH_MAX_PAGES  = 4;   // pages looked at per search step before calling it ambiguous

const QUERY_SEARCH = <<<'GQL'
query Workshop2Playlist_Search($filter: LevelItemFilter!, $first: Int!, $after: Cursor) {
  levelItems(first: $first, after: $after, filter: $filter, orderBy: [CREATED_AT_ASC, ID_ASC]) {
    totalCount
    pageInfo {
      hasNextPage
      endCursor
    }
    nodes {
      name
      fileAuthor
      author {
        steamName
      }
      level {
        xxHash
      }
    }
  }
}
GQL;

class SearchResult
{
    /** @var string|null The level's xxHash when exactly one level matched */
    public $hash = null;
    /** @var int Levels matched (a lower bound when there were more than one page of items) */
    public $matches = 0;
    /** @var bool $matches is a lower bound */
    public $more = false;
    /** @var string[] Up to three "Name by Author" examples when several matched */
    public $examples = [];
}

/**
 * Splits what the viewer typed into a name and an author:
 *   "<name> by <author>"  name and author (the last " by " splits, so names may contain "by")
 *   "by <author>"         author only
 *   "<name>"              name only
 * Returns [name|null, author|null].
 */
function parseSearch(string $text): array
{
    if (preg_match('/^by\s+(.+)$/iu', $text, $m)) {
        return [null, $m[1]];
    }
    if (preg_match('/^(.+)\s+by\s+(.+)$/iu', $text, $m)) {
        return [$m[1], $m[2]];
    }
    return [$text, null];
}

/**
 * Finds the one track a search means. Matching rules:
 * - Only tracks ZeepCentraal knows, not deleted. Case is ignored.
 * - The author is either name: the one saved in the level file, or the uploader's current Steam
 *   name (what zeepki.st shows). Examples show the Steam name.
 * - Steps, most exact first; the first step that matches anything decides:
 *     1. name equal (and author equal)
 *     2. with an author: name equal and author containing the text
 *     3. name containing the text (and author equal)
 *     4. name containing the text (and author containing the text)
 *     5. name containing every word of the text, in any order, ignoring punctuation, so
 *        "100 follower collab" finds "100 Follower - Collab" (and author containing the text)
 *   Author only: author equal, then author containing the text.
 * - The same level uploaded in several workshop items (a single and a pack) counts once.
 * - "<name> by <author>" that matches nothing is tried once more as a plain name, for track
 *   names that contain " by ". With $plainName the text is only searched as a name (used when
 *   the name or author part is too short to search for, as in "Stand by Me").
 * Exactly one level is a match; more than one is ambiguous and the viewer is asked to be
 * more specific. Throws on API failure.
 */
function searchLevels(string $text, bool $plainName = false): SearchResult
{
    if ($plainName) {
        return searchSteps($text, null);
    }
    [$name, $author] = parseSearch($text);
    $result = searchSteps($name, $author);
    if ($result->matches === 0 && $name !== null && $author !== null) {
        $result = searchSteps($text, null);
    }
    return $result;
}

/**
 * The words of a search, for matching them in any order: split on spaces and punctuation.
 * Every word is kept, so a word that tells two tracks apart ("Formula 1" and "Formula 2") is
 * never dropped. Empty when the "containing the text" step already covers it: a single word
 * that punctuation didn't change.
 */
function searchWords(string $text): array
{
    $words = preg_split('/[\s\p{P}\p{S}]+/u', $text, -1, PREG_SPLIT_NO_EMPTY);
    if (! is_array($words)) {
        return [];
    }
    $lower = function_exists('mb_strtolower') ? 'mb_strtolower' : 'strtolower';
    $words = array_values(array_unique(array_map($lower, $words)));
    if (count($words) === 1 && $words[0] === $lower(trim($text))) {
        return [];
    }
    return $words;
}

function searchSteps(?string $name, ?string $author): SearchResult
{
    // Each step is a list of conditions on the level item, all of which must hold.
    $nameIs    = $name !== null ? [['name' => ['equalToInsensitive' => $name]]] : [];
    $nameHas   = $name !== null ? [['name' => ['includesInsensitive' => $name]]] : [];
    // The author in the level file or the uploader's Steam name: viewers may know either.
    $authorMatch = function (string $op) use ($author): array {
        return [['or' => [
            ['fileAuthor' => [$op => $author]],
            ['author' => ['steamName' => [$op => $author]]],
        ]]];
    };
    $authorIs  = $author !== null ? $authorMatch('equalToInsensitive') : [];
    $authorHas = $author !== null ? $authorMatch('includesInsensitive') : [];
    $nameWords = [];
    foreach ($name !== null ? searchWords($name) : [] as $word) {
        $nameWords[] = ['name' => ['includesInsensitive' => $word]];
    }

    $steps = [];
    if ($name === null) {
        $steps[] = $authorIs;
        $steps[] = $authorHas;
    } elseif ($author === null) {
        $steps[] = $nameIs;
        $steps[] = $nameHas;
        if ($nameWords) {
            $steps[] = $nameWords;
        }
    } else {
        $steps[] = array_merge($nameIs, $authorIs);
        $steps[] = array_merge($nameIs, $authorHas);
        $steps[] = array_merge($nameHas, $authorIs);
        $steps[] = array_merge($nameHas, $authorHas);
        if ($nameWords) {
            $steps[] = array_merge($nameWords, $authorHas);
        }
    }

    foreach ($steps as $conditions) {
        $filter = ['deleted' => ['equalTo' => false], 'and' => $conditions];
        $levels = []; // xxHash => "Name by Author"
        $after  = null;
        $more   = false;
        // The same level can be in many items (a single and packs), so keep reading pages
        // until a second level shows up or the items run out.
        for ($page = 0; $page < SEARCH_MAX_PAGES; $page++) {
            $data = graphqlRequest('Workshop2Playlist_Search', QUERY_SEARCH, [
                'filter' => $filter,
                'first'  => SEARCH_PAGE,
                'after'  => $after,
            ]);
            $conn = $data['levelItems'] ?? null;
            if (! is_array($conn)) {
                throw new RuntimeException('GraphQL response missing levelItems');
            }
            foreach ($conn['nodes'] as $node) {
                $hash = $node['level']['xxHash'] ?? '';
                if ($hash !== '' && ! isset($levels[$hash])) {
                    // The Steam name, as zeepki.st shows it; the file's author when there's none.
                    $shown = (string) ($node['author']['steamName'] ?? '');
                    if ($shown === '') {
                        $shown = (string) ($node['fileAuthor'] ?? '');
                    }
                    $levels[$hash] = $node['name'] . ' by ' . ($shown !== '' ? $shown : 'Unknown');
                }
            }
            $more  = ! empty($conn['pageInfo']['hasNextPage']);
            $after = $conn['pageInfo']['endCursor'] ?? null;
            if (count($levels) > 1 || ! $more || $after === null) {
                break;
            }
        }
        if (! $levels) {
            continue;
        }

        $result          = new SearchResult();
        $result->matches = count($levels);
        $result->more    = $more;
        if ($result->matches === 1 && ! $more) {
            $result->hash = (string) array_keys($levels)[0];
        } else {
            $result->examples = array_slice(array_values($levels), 0, 3);
            // Still one level after every page looked at, with items left: can't tell.
            if ($result->matches === 1) {
                $result->matches = 2;
            }
        }
        return $result;
    }
    return new SearchResult();
}

/** Handles ?search=: finds one track and answers like a zeepki.st link for it. */
function handleSearch(string $raw): void
{
    // One line, single spaces, a sane length.
    $text = trim((string) preg_replace('/\s+/u', ' ', $raw));
    if (function_exists('mb_substr')) {
        $text = mb_substr($text, 0, SEARCH_MAX_LENGTH);
    } else {
        $text = substr($text, 0, SEARCH_MAX_LENGTH);
    }
    [$name, $author] = parseSearch($text);
    $tooShort = function (?string $s): bool {
        return $s !== null && (function_exists('mb_strlen') ? mb_strlen($s) : strlen($s)) < SEARCH_MIN_LENGTH;
    };
    // "Stand by Me" or "By Me": "Me" is too short for an author, so search the whole text as a
    // name. The whole text still has to be long enough.
    $plainName = $tooShort($name) || $tooShort($author);
    if ($plainName) {
        [$name, $author] = [$text, null];
    }
    if ($text === '' || $tooShort($name) || $tooShort($author)) {
        writeLog('[INFO] Search too short: ' . oneLine($text));
        sendError('Search for at least ' . SEARCH_MIN_LENGTH . ' characters of a track name or author', 400, 'tooShort');
        return;
    }

    $cacheKey = 'search-' . md5(function_exists('mb_strtolower') ? mb_strtolower($text) : strtolower($text));
    $cached   = cacheGet($cacheKey);
    $hash     = $cached['hash'] ?? null;
    if ($hash === null) {
        try {
            $result = searchLevels($text, $plainName);
        } catch (Throwable $e) {
            writeLog('[ERROR] GraphQL search failed for "' . oneLine($text) . '": ' . $e->getMessage());
            sendError('Could not search for tracks, please try again later', 502);
            return;
        }
        if ($result->matches === 0) {
            writeLog('[INFO] Search found nothing: ' . oneLine($text));
            sendError('No track found for "' . $text . '"', 404, 'notFound');
            return;
        }
        if ($result->hash === null) {
            $count = $result->matches . ($result->more ? '+' : '');
            writeLog("[INFO] Search matched $count levels: " . oneLine($text));
            sendJson('error', "$count tracks match \"$text\", please be more specific", 409, null, 'ambiguous', [
                'matches'  => $count,
                'examples' => $result->examples,
            ]);
            return;
        }
        $hash = $result->hash;
        cachePut($cacheKey, ['hash' => $hash]);
    }
    writeLog('[INFO] Search "' . oneLine($text) . "\" matched level $hash");
    handleLevelHash($hash);
}

// ---------------------------------------------------------------------------
// Source 2: SteamCMD (fallback)
// ---------------------------------------------------------------------------

function findSteamCmd(): string
{
    if (STEAMCMD_PATH !== '') {
        return STEAMCMD_PATH;
    }
    foreach (['/usr/bin/steamcmd', '/usr/local/bin/steamcmd', '/bin/steamcmd'] as $p) {
        if (@is_file($p) && @is_executable($p)) {
            return $p;
        }
    }
    return 'steamcmd'; // rely on PATH
}

function removeTree(string $path): void
{
    if (! is_dir($path)) {
        return;
    }
    $it = new RecursiveIteratorIterator(
        new RecursiveDirectoryIterator($path, RecursiveDirectoryIterator::SKIP_DOTS),
        RecursiveIteratorIterator::CHILD_FIRST
    );
    foreach ($it as $f) {
        $f->isDir() ? @rmdir($f->getPathname()) : @unlink($f->getPathname());
    }
    @rmdir($path);
}

function parseZeepLevel(string $filePath): ?array
{
    $contents = (string) file_get_contents($filePath);
    if (strncmp($contents, "\xEF\xBB\xBF", 3) === 0) {
        $contents = substr($contents, 3);
    }

    $parsed = json_decode($contents, true);
    if (json_last_error() === JSON_ERROR_NONE && is_array($parsed)) {
        if (! isset($parsed['level']['UID'])) {
            return null;
        }
        // "medals": { "isLegit": true, "author": 3.49, "gold": ... }
        $medals = $parsed['medals'] ?? [];
        $time   = $medals['author'] ?? null;
        $legit  = ($medals['isLegit'] ?? true) !== false;
        return [
            'UID'        => $parsed['level']['UID'],
            'Author'     => $parsed['author']['name'] ?? 'Unknown',
            'AuthorTime' => $legit && is_numeric($time) && $time > 0 && is_finite((float) $time) ? (float) $time : null,
        ];
    }

    // Legacy CSV format: first line is "?,author,uid,...", second the editor camera, third the
    // medal times "author,gold,silver,bronze,...". A level that wasn't validated has no gold time.
    $lines = preg_split('/\r?\n/', $contents, 4);
    $parts = isset($lines[0]) ? str_getcsv(trim($lines[0])) : [];
    if (count($parts) < 3) {
        return null;
    }
    $medals = isset($lines[2]) ? str_getcsv(trim($lines[2])) : [];
    $time   = $medals[0] ?? null;
    $gold   = $medals[1] ?? null;
    $valid  = is_numeric($time) && is_numeric($gold) && (float) $time > 0 && (float) $gold > 0
        && is_finite((float) $time);
    return ['UID' => $parts[2], 'Author' => $parts[1], 'AuthorTime' => $valid ? (float) $time : null];
}

/** Returns level list. Throws on failure. */
function fetchLevelsFromSteamCmd(string $workshopId, string $downloadPath, bool $useCache = true): array
{
    if (! is_dir($downloadPath) && ! @mkdir($downloadPath, 0750, true)) {
        throw new RuntimeException('Failed to create download directory');
    }

    // Only one SteamCMD at a time against the shared install dir.
    // Wait for the lock only as long as the request budget allows.
    $lock = fopen($downloadPath . '.lock', 'c');
    if (! $lock) {
        throw new RuntimeException('Could not open SteamCMD lock file');
    }
    while (! flock($lock, LOCK_EX | LOCK_NB)) {
        if (secondsLeft() < 5) {
            fclose($lock);
            throw new ServerBusyException('Timed out waiting for another SteamCMD download');
        }
        usleep(250000);
    }

    // The request ahead of us may have just fetched this same item
    if ($useCache && ($cached = cacheGet($workshopId))) {
        flock($lock, LOCK_UN);
        fclose($lock);
        writeLog("[INFO] Workshop $workshopId was fetched while waiting for the lock, using cache");
        return $cached['levels'];
    }

    $contentPath = $downloadPath . 'steamapps/workshop/content/' . APP_ID . "/$workshopId";

    try {
        $ok = false;
        for ($attempt = 1; $attempt <= MAX_ATTEMPTS; $attempt++) {
            // Leave ~3s to parse and respond; give up if there's no useful time left
            $timeout = (int) min(STEAMCMD_TIMEOUT, floor(secondsLeft() - 3));
            if ($timeout < 5) {
                throw new ServerBusyException('Not enough time left for another SteamCMD attempt');
            }
            // Never parse files left behind by an earlier, interrupted download
            removeTree($contentPath);
            $cmd = sprintf(
                'timeout %d %s +force_install_dir %s +login anonymous +workshop_download_item %d %s +quit 2>&1',
                $timeout,
                escapeshellarg(findSteamCmd()),
                escapeshellarg($downloadPath),
                APP_ID,
                escapeshellarg($workshopId)
            );

            $output = [];
            exec($cmd, $output, $rc);
            $text = implode("\n", $output);

            if (strpos($text, 'Success. Downloaded item') !== false && is_dir($contentPath)) {
                $ok = true;
                break;
            }
            writeLog("[WARN] SteamCMD attempt $attempt/" . MAX_ATTEMPTS . " failed (rc $rc) for $workshopId:\n$text");
            if ($attempt < MAX_ATTEMPTS && secondsLeft() > 10) {
                sleep(2);
            }
        }
        if (! $ok) {
            throw new RuntimeException('SteamCMD download failed');
        }

        $levels = [];
        $it     = new RecursiveIteratorIterator(new RecursiveDirectoryIterator($contentPath, RecursiveDirectoryIterator::SKIP_DOTS));
        foreach ($it as $file) {
            if (! $file->isFile() || strtolower($file->getExtension()) !== 'zeeplevel') {
                continue;
            }
            $info = parseZeepLevel($file->getPathname());
            if ($info === null) {
                writeLog('[WARN] Could not parse ' . $file->getBasename() . " (workshop $workshopId), skipping");
                continue;
            }
            $levels[] = [
                'UID'        => $info['UID'],
                'WorkshopID' => $workshopId,
                'Name'       => $file->getBasename('.' . $file->getExtension()),
                'Author'     => $info['Author'],
                'AuthorTime' => $info['AuthorTime'],
                'CreatedAt'  => null,
                'Hash'       => null,
            ];
        }
        return $levels;
    } finally {
        removeTree($contentPath);
        flock($lock, LOCK_UN);
        fclose($lock);
    }
}

// ---------------------------------------------------------------------------
// Main
// ---------------------------------------------------------------------------

if (isset($_GET['search'])) {
    handleSearch((string) $_GET['search']);
    exit;
}

$workshopUrl = (string) ($_GET['workshopUrl'] ?? '');

$levelHash = getZeepkistLevelHash($workshopUrl);
if ($levelHash !== false) {
    handleLevelHash($levelHash);
    exit;
}

$workshopId = getSteamWorkshopId($workshopUrl);
if ($workshopId === false) {
    writeLog('[ERROR] Invalid Workshop URL: ' . oneLine(substr($workshopUrl, 0, 300)));
    sendError('Invalid Workshop or zeepki.st URL', 400, 'invalid');
    exit;
}

$forceSteamCmd = ALLOW_FORCE_SOURCE && ($_GET['source'] ?? '') === 'steamcmd';

if (! $forceSteamCmd && ($cached = cacheGet($workshopId))) {
    sendJson('success', $cached['levels'], 200, $cached['source'] . '-cache');
    exit;
}

$levels = [];
$source = 'graphql';

if ($forceSteamCmd) {
    writeLog("[INFO] SteamCMD forced via query parameter for workshop $workshopId");
} else try {
    $levels = fetchLevelsFromGraphql($workshopId);
    if (! $levels) {
        writeLog("[INFO] ZeepCentraal has no levels for workshop $workshopId, falling back to SteamCMD");
    }
} catch (Throwable $e) {
    writeLog("[WARN] GraphQL lookup failed for workshop $workshopId: " . $e->getMessage() . ', falling back to SteamCMD');
}

if (! $levels) {
    $source = 'steamcmd';
    try {
        $levels = fetchLevelsFromSteamCmd($workshopId, $downloadPath, ! $forceSteamCmd);
    } catch (ServerBusyException $e) {
        writeLog("[WARN] SteamCMD busy for workshop $workshopId: " . $e->getMessage());
        header('Retry-After: 30');
        sendError('Server is busy downloading another workshop item, please try again shortly', 503);
        exit;
    } catch (Throwable $e) {
        writeLog("[ERROR] SteamCMD fallback failed for workshop $workshopId: " . $e->getMessage());
        sendError('Could not retrieve levels for this workshop item', 502);
        exit;
    }
}

if (! $levels) {
    writeLog("[ERROR] No levels found for workshop $workshopId");
    sendError('No .zeeplevel files found for this workshop item', 404, 'notFound');
    exit;
}

if (! $forceSteamCmd) {
    cachePut($workshopId, ['source' => $source, 'levels' => $levels]);
}
writeLog('[INFO] Returned ' . count($levels) . " level(s) for workshop $workshopId via $source");
sendJson('success', $levels, 200, $source);
