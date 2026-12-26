# t2j-stream

Двигун стрімінгу торентів для плагіна Jellyfin Torr2Jelly. Це клієнт BitTorrent на Go
([anacrolix/torrent](https://github.com/anacrolix/torrent) v1.66) з HTTP API, сумісним із тією
частиною TorrServer, якою користується плагін. Наявні `.strm` (`/stream?link=<hash>&index=<id>&play`)
працюють без змін.

Чого немає в TorrServer:

- **Один бюджет диска на всі торенти.** Витісняються найдавніше читані шматки, але ніколи — шматки навколо відкритого стріму. Є нижня межа вільного місця.
- **Перевірка SHA-1** для кожного шматка, знайденого на диску після перезапуску, під час його першого читання. Битий шматок не потрапить ні до плеєра, ні до пірів.
- **Приватні торенти за BEP 27:** без DHT, PEX і LSD. До приватного торента не додаються чужі трекери.
- **Події трекера:** `started`, `stopped` (і під час зупинки), `completed`, чесні `uploaded`/`downloaded`/`left`.
- **Сідування після перегляду:** до ратіо X або Y годин, з окремими правилами для трекерів і лімітом швидкості. Торент без читачів не закривається, поки політика діє.
- **Зміна порту для вхідних і `/settings set` не обривають ані торентів, ані стрімів.**
- **Режим `tunnel`:** userspace WireGuard (wireguard-go + gVisor netstack, без TUN, NET_ADMIN і root), через який іде весь трафік роя. Прокидання порту через NAT-PMP. Fail-closed: тунель лежить — трафіку роя немає.
- **Prometheus `/metrics`** і структуровані логи (JSON).

## Збірка

Потрібен Go ≥ 1.25. CGO не потрібен.

```sh
go build ./cmd/t2j-stream           # для своєї платформи
scripts/build.sh 0.1.0              # dist/t2j-stream_<os>_<arch>[.exe] + SHA256SUMS
go test -race ./...
```

Платформи: linux/amd64, linux/arm64, windows/amd64, darwin/amd64, darwin/arm64. Бінарники статичні,
uTP — чиста реалізація на Go.

## Запуск

```
t2j-stream serve --data-dir DIR --cache-dir DIR [--listen 127.0.0.1:8090] [--config FILE]
                 [--api-token-file FILE] [--log-file FILE] [--log-level info] [--log-format json]
                 [--exit-with-stdin]
t2j-stream version                                   # JSON: version, api, commit, go, anacrolix, os, arch
t2j-stream import-torrserver --data-dir DIR --db FILE  # копія config.db TorrServer, двигун зупинений
```

- **Пріоритет налаштувань:** значення за замовчуванням < змінні `T2J_*` < `config.json` < прапорці.
- **`--listen`** за замовчуванням `127.0.0.1:8090`, або `T2J_HTTP_ADDR`. Адреса не на loopback вимагає токена (`--api-token-file` або `T2J_API_TOKEN_FILE`), інакше двигун не стартує (код 2).
- **`--log-file`:** лог у файл із ротацією 10 МБ × 5; паніки теж потрапляють туди.
- **`--exit-with-stdin`:** EOF на stdin — коректне завершення, як після SIGTERM. Для режиму «двигун живе, доки живе Jellyfin».
- **Завершення:** SIGTERM / SIGINT, на Windows CTRL_C / CTRL_BREAK, або `POST /t2j/shutdown`. Трекери отримують `stopped` (до 5 с).
- **Коди виходу:**
  - 0 — нормально;
  - 1 — помилка;
  - 2 — поганий конфіг чи аргументи (рядок у stderr);
  - 3 — data-dir зайнятий іншим екземпляром;
  - 4 — порт API зайнятий.
- **Підхоплення запущеного екземпляра.** Щойно API почав слухати, `<data-dir>/engine.json` отримує `pid`, `listen`, `version`, `api` і `instance_id` (постійний для data-dir). Під час коректного завершення файл видаляється. Плагін за ним знаходить уже запущений двигун.

Каталог кешу належить лише двигуну: не діліть його з TorrServer і не кладіть у кеш Jellyfin
(його задача очищення видаляє старі файли).

## Конфігурація

`config.json` (snake_case; усі поля необов'язкові; розміри в байтах, час — у секундах):

```json
{
  "api_version": 1,
  "listen": "127.0.0.1:8090",
  "cache": {"budget_bytes": 322122547200, "min_free_bytes": 21474836480, "min_free_percent": 5},
  "network": {
    "mode": "direct",
    "peer_port": 0, "port_file": "",
    "utp": true, "dht": false, "pex": true, "lpd": false, "ipv6": false,
    "conns_per_torrent": 50, "upload_limit_bytes": 5242880, "download_limit_bytes": 0,
    "private_tracker_hosts": ["tracker.example.org"],
    "tunnel": {
      "wireguard_conf_file": "/path/wg.conf", "wireguard_conf": "",
      "nat_pmp": true, "nat_pmp_gateway": "", "nat_pmp_interval_seconds": 45, "retry_seconds": 30,
      "fetch_links_via_tunnel": false
    }
  },
  "seeding": {
    "enabled": true, "ratio": 1.0, "hours": 168, "max_active": 30, "max_incomplete": 10,
    "min_share": 0.1, "min_bytes": 524288000,
    "limit_while_streaming_bytes": 1048576, "resume": true,
    "rules": [{"tracker_host": "utp.to", "ratio": 0, "hours": 168}]
  },
  "stream": {"max_concurrent": 32, "readahead_bytes": 67108864, "protect_edges_bytes": 16777216,
             "linger_seconds": 60, "linger_max_seconds": 3600, "metadata_timeout_seconds": 60},
  "identity": {"peer_id_prefix": "", "user_agent": "", "client_version": ""},
  "log": {"level": "info", "format": "json"}
}
```

- **Бюджет і вільне місце.** Витіснення стартує, коли зайнято більше `budget_bytes` або вільного менше за більше з `min_free_bytes` і `min_free_percent`. Шматки навколо позиції кожного стріму (до readahead) і перші/останні `protect_edges_bytes` файлу (індекси MKV/MP4) не витісняються.
- **Сідування.** Після останнього читача торент сідує, поки його ратіо (усі сесії) менше `ratio` і не минуло `hours`; `ratio: 0` скрізь означає «лише час», вимикає сідування `enabled: false`.
  - Сідування стартує лише після справжнього перегляду: стріми сесії прочитали, і рій віддав, щонайменше менше з `min_share` торента і `min_bytes`. Тож ffprobe і прогрів його не вмикають.
  - Правило з `rules`, чий `tracker_host` збігається з хостом одного з трекерів торента, замінює загальні значення. За замовчуванням є правило для `utp.to`: 7 днів, лише час (H&R у UNIT3D). Порожній список `"rules": []` його прибирає.
  - Поки торент сідує, його шматки «м'яко» закріплені від витіснення. Якщо бюджет їх не вміщає, першими йдуть вікна, що закінчуються раніше (з попередженням у лозі).
  - Одночасно сідує не більше `max_active` торентів, із них недокачаних (`left > 0`) — не більше `max_incomplete`: трекери обмежують кількість одночасних завантажень. Торенти, яким сідування належить за правилом хоста з `hours > 0` (H&R), сідують завжди: вони займають слоти першими, а ліміти діють для решти. Якщо таких більше за `max_active`, у лог іде попередження. Так само ліміти застосовуються, коли сідування відновлюється після рестарту. Докачування заради сідування двигун не робить.
  - Поки йде стрім, торенти, що лише сідують, ділять ліміт `limit_while_streaming_bytes`. Після рестарту незавершене сідування відновлюється.
- **Приватні трекери.** Якщо задано `network.private_tracker_hosts`, приватний торент анонсує лише на трекери з цими хостами (суфікс), решта пропускається з попередженням. Імпорт із TorrServer залишає приватному торенту лише перший рівень трекерів без відомих ретрекерів TorrServer; база, імпортована раніше, чиститься один раз під час старту.
- **Readahead** починається з 16 МБ і росте разом із суцільним читанням до `readahead_bytes`.
- **`linger_seconds`** — скільки торент лишається в рої після останнього читача, навіть без політики сідування.
- **`stream.max_concurrent`** — найбільше стрімів одночасно (далі 503).
- **Ідентичність** за замовчуванням чесна:
  - peer-id `-GT0003-` (anacrolix);
  - User-Agent і версія в extended handshake — `t2j-stream/<версія> anacrolix/<версія>` (≤ 64 символи, без слів, які фільтрують трекери на UNIT3D).
  - Під інший клієнт двигун не маскується.

Змінні оточення для тих самих налаштувань (зручно в Docker):

- **API і каталоги:** `T2J_HTTP_ADDR`, `T2J_DATA_DIR`, `T2J_CACHE_DIR`.
- **Кеш:** `T2J_CACHE_BUDGET` (наприклад `300G`), `T2J_MIN_FREE`, `T2J_MIN_FREE_PERCENT`.
- **Порт:** `T2J_PEER_PORT`, `T2J_PORT_FILE`.
- **Мережа:** `T2J_NETWORK_MODE`, `T2J_WG_CONF_FILE`, `T2J_NAT_PMP`, `T2J_NAT_PMP_GATEWAY`, `T2J_NAT_PMP_INTERVAL` (мін. 5 с), `T2J_TUNNEL_RETRY`, `T2J_DHT`, `T2J_PEX`, `T2J_LPD`, `T2J_UTP`, `T2J_IPV6`, `T2J_CONNS_PER_TORRENT`.
- **Швидкість:** `T2J_UPLOAD_LIMIT`, `T2J_DOWNLOAD_LIMIT`, `T2J_SEED_LIMIT_WHILE_STREAMING`.
- **Сідування:** `T2J_SEED_RATIO`, `T2J_SEED_TIME` (`168h`), `T2J_SEED_MAX_ACTIVE`, `T2J_SEED_RESUME`.
- **Стрім:** `T2J_LINGER`, `T2J_LINGER_MAX`, `T2J_READAHEAD`, `T2J_PROTECT_EDGES`, `T2J_METADATA_TIMEOUT`, `T2J_STALL_THRESHOLD`.
- **Ідентичність:** `T2J_PEER_ID_PREFIX`, `T2J_USER_AGENT`, `T2J_CLIENT_VERSION`.
- **Приватні трекери, сідування, стріми:** `T2J_PRIVATE_TRACKER_HOSTS` (через кому), `T2J_SEED_ENABLED`, `T2J_SEED_MAX_INCOMPLETE`, `T2J_MAX_STREAMS`.
- **Probe трекерів:** `T2J_PROBE_MIN_INTERVAL` (`10m`, на торент).
- **Токен:** `T2J_API_TOKEN_FILE`.
- **Інше:** `T2J_ECHO_VERSION`, `T2J_FFPROBE`, `T2J_LOG_LEVEL`, `T2J_LOG_FORMAT`, `T2J_DEBUG`.

## HTTP API

### Сумісне з TorrServer

- `GET /echo` → рядок версії (`T2J_ECHO_VERSION`, за замовчуванням `t2j-stream/<версія>`).
- `POST /torrents`, дії:
  - `list` — масив, `[]` якщо порожньо; для збережених торентів `data` дослівно, як у TorrServer;
  - `get` — статус або 404 без тіла;
  - `add` — magnet, хеш або http(s)-посилання на .torrent;
  - `set` — порожній title стає ім'ям торента; poster і category замінюються навіть порожніми; data — лише непорожня;
  - `rem` — з клієнта (stopped), бази й кешу;
  - `drop`, `wipe`;
  - `probe` (не з TorrServer, див. нижче).
  - Відповіді мають ключі й omitempty TorrServer `state.TorrentStatus`; `stat` 0–5 з тими самими рядками.
    Єдине додаткове поле — `trackers` (останній probe), відсутнє, доки торент не перевіряли.
- `POST /torrent/upload` — multipart, будь-яке поле файлу, плюс `save`, `title`, `category`, `poster`, `data`. Присутнє `save` з будь-яким значенням означає «зберегти», як у TorrServer. Один файл — об'єкт, кілька — масив.
- `GET|HEAD /stream?link=…&index=…&play` (і `/stream/<ім'я>?…`, `/play/<hash>/<id>`):
  - Range/206, HEAD, ETag, Last-Modified, Content-Type медіа;
  - HEAD для збереженого торента відповідає з бази, не будячи торент у рої;
  - нумерація файлів — як у TorrServer MatriX.147+: v1-список файлів разом із padding, «природне» сортування шляхів, `id = позиція + 1`; торент з одним файлом ігнорує `index`;
  - `&stat` — статус, `&preload` — підвантажити початок, `&save` — зберегти;
  - без токена — лише голий хеш відомого торента; magnet, http-посилання і `&save` вимагають токена;
  - невідомий хеш — 404, без `index` — 400, невідомий id — 404.
- `POST /settings` `get` / `set` / `def`. `set` зливає лише передані ключі й нічого не обриває. Що означають поля:
  - `CacheSize` → загальний бюджет, якщо бюджет не задано явно в env чи config;
  - `TorrentDisconnectTimeout` → linger, обрізаний до `linger_max_seconds`;
  - `PeersListenPort` → порт наживо;
  - `UploadRateLimit` / `DownloadRateLimit` (КіБ/с) → ліміти, якщо не задано явно;
  - `ConnectionsLimit` → з'єднань на торент;
  - решта зберігається й повертається як є.
- `POST /torrents` `{"action":"probe","hash":"…"}` — разовий анонс збереженого торента його власним
  трекерам: чи вони ще його знають. На кожен трекер `started`, далі `stopped` — завжди, крім явної
  відмови трекера (і після тайм-ауту чи мережевої помилки: трекер міг узяти `started`), з одним
  повтором. `uploaded=0`, `downloaded=0`, `left` чесний (розмір мінус те, що в кеші). Ідентичність
  та сама, що в клієнта (peer id, key, User-Agent, порт), мережа та сама (у режимі тунелю — тунель).
  Якщо тим часом торент підхопив клієнт (почався стрім), `stopped` більше не шлеться, а наприкінці,
  через 2 с після останнього запиту, клієнт анонсує ще раз — останнє слово за ним.
  - Відповідь: `{"hash","probed","trackers","retry_after","note"}`. `probed:false` і `note`:
    `active` (торент у клієнті, його анонси свої), `too soon` (не частіше ніж раз на
    `T2J_PROBE_MIN_INTERVAL`, 10 хв; `retry_after` — секунди), `no info` (магнет без info),
    `no trackers` (немає трекерів, які можна питати: лише wss, або приватний торент без
    `private_tracker_hosts`), `network down` (тунель лежить: нічого не записується).
  - Один probe за раз: поки триває інший — 429 `probe busy` з `Retry-After: 10`, без очікування.
  - `trackers: [{host, tier, ok, error, at, fails, seeders, leechers, lastOk}]`, `at`/`lastOk` —
    unix-секунди. `error` — failure reason трекера (HTTP) або його повідомлення (UDP), інакше
    короткий опис; з тексту вирізаються частини URL трекера, довші за 8 символів (passkey у шляху
    чи query), URL скорочуються до хоста, довжина — до 200 символів. `fails` — невдалих probe
    поспіль; `seeders`/`leechers` — з останньої вдалої відповіді (`lastOk`). Трекер, якого не
    встигли спитати за загальні 90 с (або обірваний ними), не вважається невдалим: його запис
    лишається як був. Стан зберігається в базі.
  - Приватний торент питає лише трекери з `private_tracker_hosts`; решта отримують
    `error: "not in private_tracker_hosts"`. Без списку приватний торент не перевіряється зовсім.
    wss пропускаються. Запити до одного хоста щонайменше за 2 с. Режиму scrape немає (`"mode"`
    лише `announce`).
  - Невідомий хеш — 404. Вимагає токена, як add/set.
- `GET /ffp/status`, `GET /ffp/<hash>/<id>` — ffprobe, якщо бінарник є (`T2J_FFPROBE` або в PATH).
- `GET /metrics` — Prometheus.

### Власне, `/t2j`

- `GET /t2j/version`.
- `GET /t2j/health` — завжди 200, поки процес живий. Поля:
  - `status` (`ok` / `degraded`) і `status_reason`;
  - `streams`, `torrents{stored,loaded,seeding}`, `cache{used,budget,disk_free,min_free}`;
  - `network{mode,peer_port,port_source,tunnel{state,last_handshake,endpoint,forwarded_port,port_renewed_at,public_ip,error}}`.
- `GET /t2j/config` — чинний конфіг (WireGuard-ключ замасковано як `***`).
- `PATCH /t2j/config` — JSON merge-patch над шаром явно заданих полів (config.json).
  - Відповідь: `{"applied": [...], "restart_required": [...], "config": {...}}`. Незмінені значення — no-op.
  - Поле, якого патч не стосується, лишається незаданим: наприклад, бюджет без явного значення і далі слухає `/settings` CacheSize. Явно заданий у config чи env бюджет `/settings` не перекриває.
  - Наживо: кеш, режим мережі, порт, ліміти, тунель, сідування, стрім, `log.level`.
  - Перезапуску потребують `listen`, `network.utp|dht|pex|lpd|ipv6`, `identity.*`, `log.format`: anacrolix бере їх під час створення клієнта.
  - Зміни записуються атомарно в `--config` (права 0600), лише явно задані поля.
- `POST /t2j/import/torrserver` — multipart, поле `db` (копія config.db), або `{"path": "/abs/config.db"}`. Відповідь `{"imported","updated","skipped","errors"}`. `data` переноситься дослівно.
- `POST /t2j/import/torrserver-cache` — `{"path": "/abs/<TorrentsSavePath>", "hashes": [...]}`, `hashes` необов'язковий. Фоново копіює шматки з кешу TorrServer (`<hash>/<index>`) для торентів, відомих двигуну разом з info. Беруться лише файли повної довжини з правильним SHA-1, свіжіші за mtime першими, поки є місце в бюджеті й над нижньою межею вільного місця. Джерело лише читається.
- `GET /t2j/import/status` — `{"state": "idle|running|done|failed", "torrents_done", "torrents_total", "pieces_ok", "pieces_bad", "pieces_skipped", "bytes_imported", "stopped_by", "error"}`.
- `GET /t2j/trackers/private-hosts` — підказка для `network.private_tracker_hosts`: зареєстровані домени (eTLD+1) першого рівня трекерів приватних торентів у базі. Відповідь: `{"hosts":[{"host":"example.org","torrents":12,"trackers":["bt.example.org"]}],"private_torrents":12,"torrents_without_trackers":0}`, за `torrents` спаданням. Лише імена хостів (IP і однослівні імена — як є), нічого не будить. Вимагає токена (без токена — лише з loopback).
- `POST /t2j/shutdown`.
- `GET /t2j/debug/client` — текстовий стан клієнта anacrolix (трекери, піри).

### Токен

З `--api-token-file` мутуючі виклики вимагають `Authorization: Bearer <token>` або Basic із
токеном як паролем (логін будь-який):

- `/torrents` add/set/rem/drop/wipe/probe;
- `/torrent/upload`;
- `/settings` set/def;
- `/stream` з magnet, http-посиланням або `&save`;
- `PATCH /t2j/config`, `/t2j/shutdown`, `POST /t2j/import/*`.

Без токена двигун слухає лише loopback, а `PATCH /t2j/config`, імпорти й shutdown відповідають
лише клієнтам з цієї машини. `/t2j/debug/*` (дамп містить адреси трекерів) — лише з налаштованим
токеном. Стріми за голим хешем і читання відкриті: `.strm` не несуть облікових даних. Адреси
трекерів, magnet-посилання і ключі індексаторів у логах і текстах помилок скорочуються до хоста.

## Мережа

Увесь трафік роя йде через одну групу сокетів: TCP і uTP пірів, HTTP- і UDP-трекери, вебсіди,
метадані за посиланнями, DHT bootstrap. Тому порт і мережа змінюються без перестворення
клієнта.

- **Зміна порту:**
  - джерела — `peer_port`, `/settings` PeersListenPort, `port_file` (gluetun `forwarded_port`) або NAT-PMP;
  - відкриваються нові сокети, старі закриваються, трекери отримують повторний анонс;
  - TCP-з'єднання пірів живуть, uTP-з'єднання перепідключаються, стріми не помічають.
- **`direct`:** мережа хоста.
- **`tunnel`:**
  - WireGuard з `wireguard_conf_file` (wg-quick: `[Interface]` PrivateKey/Address/DNS/MTU, `[Peer]` PublicKey/PresharedKey/Endpoint/AllowedIPs/PersistentKeepalive) у власному netstack процесу;
  - на мережі хоста — лише UDP самого WireGuard до endpoint;
  - DNS — через DNS із конфігу, всередині тунелю. Імена UDP-трекерів двигун резолвить сам, бо anacrolix резолвив би їх системним DNS;
  - WebTorrent (wss/WebRTC), проксі з оточення, LPD, IPv6 і UPnP вимкнені.
  - **Fail-closed:** якщо тунель не піднявся або лежить, сокети прив'язані до «мертвої» мережі — жодного з'єднання на мережі хоста. Віддача вже закешованого працює. Двигун пробує знову кожні `retry_seconds` (30 с).
  - **Прокидання порту (ProtonVPN):** NAT-PMP до шлюзу (за замовчуванням перший DNS з конфігу, у ProtonVPN 10.2.0.1). Запити UDP і TCP мають вигляд internal 0, suggested 1, 60 с і оновлюються кожні 45 с; отриманий порт стає портом для вхідних.
  - Завантаження `.torrent` за http-посиланням іде повз тунель (зазвичай це Prowlarr у локальній мережі), якщо не ввімкнено `fetch_links_via_tunnel`.

## Метрики

Префікс `t2j_`:

- **Стріми:**
  - `stream_ttfb_seconds{cache=warm|cold}` — час до першого байта;
  - `stream_stalls_total`, `stream_stall_seconds` — читання довші за `T2J_STALL_THRESHOLD`;
  - `streams_active`, `stream_requests_total{method,code}`, `stream_bytes_total`, `stream_start_errors_total{reason}`.
- **Кеш:**
  - `cache_used_bytes`, `cache_budget_bytes`, `cache_budget_ratio`, `disk_free_bytes`, `disk_min_free_bytes`;
  - `cache_evicted_bytes_total`, `cache_verified_pieces_total`, `cache_verify_failures_total`, `cache_writes_refused_total`.
- **Торенти й рій:**
  - `torrents_stored|loaded|seeding`;
  - `peers_connected`, `seeders_connected`, `peers_known`;
  - `download_speed_bytes`, `upload_speed_bytes`, `downloaded_bytes_total`, `uploaded_bytes_total`, `piece_hash_failures_total`.
- **Мережа й налаштування:** `peer_port`, `peer_port_changes_total{result}`, `upload_limit_bytes`, `torrent_loads_total{reason}`, `torrent_unloads_total{reason}`, `settings_sets_total`.
- **Трекери:** `tracker_probes_total{host,result=ok|failure|error}` — probe: прийнято / трекер відмовив / не відповів.

У логах (JSON, slog):

- рядок `stream` на кожен запит: hash, файл, Range, статус, байти, ttfb, тривалість, warm, зависання, піри;
- `stream stall`;
- `torrent loaded` / `unloaded` (з причиною);
- `torrent seeding after viewing`;
- `cache: eviction`;
- `peer port changed`;
- `settings applied` / `config patched`;
- `tunnel up` / `reconnected`;
- `tracker probe` на кожен трекер: hash, трекер (лише хост), результат, сідери/лічери, помилка.

## Тіньовий запуск поруч із TorrServer

`deploy/docker-compose.shadow.yml`: образ із `Dockerfile` (статичний бінарник на scratch, не root)
у мережі gluetun (`network_mode: service:gluetun`), HTTP на 8091, свій peer-порт (не прокинутий:
його тримає TorrServer), свої каталоги даних і кешу.

```sh
docker compose -f docker-compose.yml -f t2j-stream/deploy/docker-compose.shadow.yml up -d --build t2j-stream
curl http://<gluetun>:8091/t2j/health
```

Імпорт бібліотеки з копії config.db TorrServer (двигун зупинений, або через API):

```sh
docker compose run --rm --entrypoint /t2j-stream t2j-stream import-torrserver --data-dir /data --db /data/torrserver-config.db
```

## Обмеження й відомі речі

- Шматок, знайдений на диску після перезапуску, вважається готовим ще до перевірки SHA-1, яка відбувається під час першого читання. До того він рахується в `left` і в bitfield для пірів. Якщо перевірка не пройде, шматок видаляється й качається знову: пір отримає відмову на запит, `left` трохи зросте. Плеєр і піри непервірених даних не отримують.
- **Торент без info (magnet, голий хеш).** Поки не відомо, чи він приватний, він анонсує на трекери з посилання, окрім хостів із `private_tracker_hosts`. anacrolix при цьому шле `left=-1`, що публічні трекери приймають. Коли прийдуть метадані, список трекерів перебудовується вже з урахуванням private. **Приватні торенти додавайте лише з .torrent.**
- **Записи, імпортовані з TorrServer без info.** Імовірно приватні, тож до приходу метаданих анонсують лише на `private_tracker_hosts`, а якщо список не задано — нікуди.

- `&m3u`, `/viewed`, DLNA і веб-інтерфейс TorrServer не реалізовані: плагін їх не використовує.
- Магнет без метаданих при ввімкненому DHT анонсується в DHT ще до того, як відомий прапорець private. Тому DHT за замовчуванням вимкнений.
- Нумерація файлів відповідає TorrServer MatriX.147+ (2026-10-13 сортування змінилося для номерів без провідних нулів). `.strm`, створені старішим TorrServer, вже зараз можуть вказувати на інший файл; імпорт переносить `data` дослівно.
- Перемикання uTP, DHT, PEX, LPD, IPv6 та ідентичності потребує перезапуску (див. `PATCH /t2j/config`).
