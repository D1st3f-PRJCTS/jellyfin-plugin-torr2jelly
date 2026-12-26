// Loaded before the search integration, which hands over its helpers. Three parts:
//  - "I want to watch": a TMDb search on the Jellyfin search page for users who cannot search the trackers, and a
//    request button per title;
//  - "My requests" on the home page (only when the user has any);
//  - "Why is it not here" on the page of a movie or series that has no stream (yet): state, last and next check,
//    the candidates of the last check and why each was rejected, and the actions (take this one, search by hand,
//    check now) for administrators.
// Everything is loaded on demand (when such a page is shown), cached briefly and never polled in the background.
window._t2jCreateRequests = function (host) {
    'use strict';
    var esc = host.escape;
    var stopped = false;
    var configCache = null;      // { user, at, promise }
    var searchSeq = 0, searchAbort = null, searchQuery = '', searchStates = {};
    var homeSection = null, homeCache = null, homeLoading = false, homeShowAll = false;
    var why = { itemId: null, at: 0, data: null, stale: [], loading: false, seq: 0, panel: null, polling: 0, stalePolling: 0, takeStates: {}, showAll: false, version: 0 };

    function t(uk, en) { return host.lang() === 'uk' ? uk : en; }
    function icon(name, cls) { return host.icon(name, cls); }

    // The host serialises PascalCase, but accept camelCase too (older proxies, other clients).
    function normalize(value) {
        if (Array.isArray(value)) return value.map(normalize);
        if (!value || typeof value !== 'object') return value;
        var result = {};
        Object.keys(value).forEach(function (key) { result[key.charAt(0).toUpperCase() + key.slice(1)] = normalize(value[key]); });
        return result;
    }

    async function api(path, options) {
        options = options || {};
        options.headers = host.auth();
        var res = await fetch(host.url('Plugins/Torr2Jelly/' + path), options);
        if (res.status === 204) return null;
        var data = await res.json().catch(function () { return {}; });
        if (!res.ok) {
            var error = new Error((data && (data.error || data.Error)) || ('HTTP ' + res.status));
            error.status = res.status;
            error.code = (data && (data.code || data.Code)) || '';
            throw error;
        }
        return normalize(data);
    }

    var style = document.createElement('style');
    style.id = 't2j-requests-styles';
    // Layout glue only; colours are Jellyfin theme variables with Jellyfin's own defaults.
    style.textContent = `
        .t2j-req-section, .t2j-myreq { margin-bottom: 1.5em; }
        .t2j-req-row .listItemBody, .t2j-why-cand .listItemBody { min-width: 0; }
        .t2j-req-poster { flex-shrink: 0; width: 2.6em; height: 3.9em; margin: 0 0 0 .9em; background-size: cover; background-position: center; background-repeat: no-repeat; border-radius: 2px; }
        .t2j-req-chip-ok { color: var(--jf-palette-success-main, #66bb6a); border-color: var(--jf-palette-success-main, #66bb6a); }
        .t2j-req-chip-warn { color: var(--jf-palette-warning-main, #ffa726); border-color: var(--jf-palette-warning-main, #ffa726); }
        .t2j-req-chip-bad { color: var(--jf-palette-error-main, #c62828); border-color: var(--jf-palette-error-main, #c62828); }
        .t2j-req-msg { white-space: normal; overflow-wrap: anywhere; }
        .t2j-req-open { cursor: pointer; }
        .t2j-req-open:hover .t2j-title, .t2j-req-open:focus-visible .t2j-title { text-decoration: underline; }
        .t2j-why { margin: 0 0 1.5em; max-width: 60em; min-width: 0; }
        .t2j-why > .sectionTitle { margin: 0 0 .4em; }
        .t2j-why-lines { display: flex; flex-direction: column; gap: .25em; }
        .t2j-why-lines .fieldDescription { margin: 0; padding: 0; white-space: normal; overflow-wrap: anywhere; }
        .t2j-why-stale { margin-top: .6em; }
        .t2j-why-actions { display: flex; flex-wrap: wrap; align-items: center; gap: .5em; margin: .7em 0 .3em; }
        .t2j-why-actions .emby-button { margin: 0; }
        .t2j-why-actions .t2j-btn-icon { margin-inline-end: .4em; }
        .t2j-why-counts { display: flex; flex-wrap: wrap; gap: .25em .5em; margin: .5em 0 0; }
        .t2j-why-counts .mediaInfoItem { margin: 0; }
        .t2j-why-reject { color: var(--jf-palette-error-main, #ef5350); }
        .t2j-why-cand .t2j-why-reason { white-space: normal; overflow-wrap: anywhere; }
        @media (max-width: 30em) {
            .t2j-why-actions .emby-button { flex: 1 1 100%; justify-content: center; }
        }
    `;
    document.head.appendChild(style);

    // ------------------------------------------------------------------------------------------------------------
    // Texts
    // ------------------------------------------------------------------------------------------------------------

    function stateText(state) {
        switch (state) {
            case 'pending': return t('Чекає схвалення', 'Waiting for approval');
            case 'rejected': return t('Відхилено', 'Rejected');
            case 'searching': return t('Шукаю роздачу', 'Looking for a release');
            case 'ready': return t('Готово', 'Ready');
            case 'not_found': return t('Немає роздачі', 'No release yet');
            case 'error': return t('Проблема', 'Problem');
            default: return state || '';
        }
    }

    function stateChipClass(state) {
        if (state === 'ready') return 't2j-req-chip-ok';
        if (state === 'not_found' || state === 'pending') return 't2j-req-chip-warn';
        if (state === 'error' || state === 'rejected') return 't2j-req-chip-bad';
        return 't2j-chip-primary';
    }

    function reasonText(code) {
        var map = {
            no_verified_release: t('на трекерах немає роздачі, що точно є цим фільмом', 'no tracker release is verifiably this movie'),
            no_verified_files: t('роздачі знайдено, але жодна не містить рівно один файл фільму', 'releases were found, but none holds exactly one movie file'),
            metadata_unavailable: t('не вдалося завантажити .torrent роздачі', 'the .torrent could not be downloaded'),
            search_failed: t('пошук на трекерах не вдався', 'the tracker search failed'),
            torrserver_unavailable: t('TorrServer недоступний', 'TorrServer is not reachable'),
            write_failed: t('не вдалося записати файли', 'the files could not be written'),
            category_unavailable: t('у налаштуваннях немає категорії для цього типу', 'no category of this type is configured'),
            tmdb_key_missing: t('немає ключа TMDb', 'no TMDb key'),
            tmdb_key_invalid: t('TMDb відхилив ключ', 'TMDb rejected the key'),
            tmdb_failed: t('TMDb недоступний', 'TMDb is not reachable'),
            discovery_busy: t('сервер зайнятий, спробуйте пізніше', 'the server is busy, try again later'),
            discovery_timeout: t('пошук тривав задовго', 'the search took too long'),
            start_failed: t('не вдалося почати пошук', 'the search could not start'),
            not_started: t('пошук не почався; схваліть ще раз', 'the search did not start; approve it again'),
            auto_off: t('автоматичний пошук вимкнено: шукатиме знову, лише коли адміністратор запустить перевірку', 'automatic search is off: it is searched for again only when the administrator runs a check'),
            missing: t('серії вийшли, роздачі ще немає', 'episodes have aired, no release yet'),
            placeholder: t('серіал лише заглушкою', 'the series is only a placeholder'),
            duplicate: t('серіал лежить у кількох теках', 'the series is in several folders'),
            no_id: t('немає id TMDb/IMDb', 'no TMDb/IMDb id'),
            disabled: t('стеження вимкнено', 'watching is off'),
            error: t('помилка перевірки', 'the check failed')
        };
        return map[code] || code || '';
    }

    // A language's name for the item page texts (ISO 639-1; the server recognises these).
    function langName(code) {
        var names = {
            uk: ['Українська', 'Ukrainian'], en: ['Англійська', 'English'], pl: ['Польська', 'Polish'], de: ['Німецька', 'German'],
            fr: ['Французька', 'French'], es: ['Іспанська', 'Spanish'], it: ['Італійська', 'Italian'], ja: ['Японська', 'Japanese'],
            ko: ['Корейська', 'Korean'], zh: ['Китайська', 'Chinese'], cs: ['Чеська', 'Czech'], pt: ['Португальська', 'Portuguese'],
            tr: ['Турецька', 'Turkish'], ru: ['Російська', 'Russian']
        };
        var n = names[String(code || '').toLowerCase()];
        return n ? t(n[0], n[1]) : String(code || '').toUpperCase();
    }

    function rejectionText(code) {
        var map = {
            not_freeleech: t('не freeleech', 'not freeleech'),
            no_seeders: t('немає сідів', 'no seeders'),
            id_conflict: t('інший id', 'another id'),
            id_missing: t('без IMDb/TMDb id', 'no IMDb/TMDb id'),
            not_single_movie: t('не один фільм', 'not a single movie'),
            title_or_year_mismatch: t('назва чи рік не збігаються', 'title or year differ'),
            unsafe_files: t('небезпечні файли', 'unsafe files'),
            ambiguous_files: t('не рівно один відеофайл', 'not exactly one video file'),
            file_title_mismatch: t('назва файлу не збігається', 'file name differs'),
            metadata_unavailable: t('.torrent не завантажився', '.torrent not downloaded'),
            hash_mismatch: t('хеш не збігається', 'hash mismatch'),
            torrent_already_present: t('торент уже є', 'torrent already present'),
            no_ukrainian: t('немає озвучки бажаною мовою', 'not in the preferred audio language'),
            resolution_too_high: t('роздільність понад межу', 'resolution above the limit'),
            too_large: t('завеликий', 'too large'),
            too_small: t('замалий', 'too small'),
            dv_without_hdr: t('DV без HDR10', 'DV without HDR10'),
            title_mismatch: t('без id, назва не збігається точно', 'no id, title not exact'),
            wrong_season: t('інший сезон', 'another season'),
            nothing_new: t('немає нових серій', 'nothing new'),
            no_wanted_episodes: t('немає потрібних серій', 'no wanted episodes'),
            already_held: t('уже в TorrServer чи бібліотеці', 'already in TorrServer or the library'),
            other_release: t('інший реліз (вимкнено)', 'other release (off)'),
            no_torrent_file: t('лише magnet, нема чим перевірити', 'magnet only, nothing to verify'),
            torrserver_rejected: t('TorrServer не прийняв', 'TorrServer refused it'),
            torrserver_unavailable: t('TorrServer недоступний', 'TorrServer not reachable'),
            write_failed: t('не вдалося записати', 'write failed'),
            file_metadata_mismatch: t('файли не збігаються з .torrent', 'files differ from the .torrent'),
            intake_superseded: t('перебито іншим додаванням', 'superseded by another add'),
            recovery_pending: t('чекає відновлення', 'recovery pending'),
            ukr_external_only: t('бажана мова лише окремим аудіофайлом', 'the preferred language only as a separate audio file'),
            ukr_not_delivered: t('ця роздача вже не дала бажаної мови', 'this release did not deliver the preferred language before'),
            stale_release: t('той самий мертвий торент', 'the dead torrent itself'),
            same_torrent: t('знову той самий торент', 'the same torrent again'),
            missing_episodes: t('бракує серій старого', 'lacks episodes of the old one'),
            season_numbering: t('інша нумерація', 'numbered differently'),
            playing: t('чекає: старе зараз дивляться', 'waits: the old one is playing'),
        };
        // The rejections about the preferred audio language name it; without a known language, in general words.
        var pref = host.preferredLang ? host.preferredLang() : '';
        var lang = pref ? langName(pref) : '';
        var langMap = {
            no_preferred_audio: lang ? t('немає озвучки мовою «' + lang.toLowerCase() + '»', 'no ' + lang + ' audio') : t('немає озвучки бажаною мовою', 'not in the preferred audio language'),
            preferred_audio_external_only: lang ? t('мова «' + lang.toLowerCase() + '» лише окремим аудіофайлом', lang + ' only as a separate audio file') : t('бажана мова лише окремим аудіофайлом', 'the preferred language only as a separate audio file'),
            preferred_audio_not_delivered: lang ? t('ця роздача вже не дала мову «' + lang.toLowerCase() + '»', 'this release did not deliver ' + lang + ' audio before') : t('ця роздача вже не дала бажаної мови', 'this release did not deliver the preferred language before')
        };
        return langMap[code] || map[code] || code || '';
    }

    function errorText(error) {
        var code = error && error.code;
        if (code === 'quota_exceeded') return t('Ліміт запитів вичерпано. Спробуйте пізніше.', 'Request limit reached. Try again later.');
        if (code === 'requests_disabled') return t('Запити вимкнено.', 'Requests are turned off.');
        if (code === 'in_library') return t('Це вже є в медіатеці.', 'This is already in the library.');
        if (code === 'tmdb_key_missing') return t('Адміністратор ще не додав ключ TMDb.', 'The administrator has not added a TMDb key yet.');
        if (code === 'tmdb_key_invalid' || code === 'tmdb_failed') return reasonText(code);
        if (error && error.status === 401) return t('Потрібно знову увійти в Jellyfin.', 'Please sign in to Jellyfin again.');
        if (error && error.status === 403) return t('Недостатньо прав для цієї дії.', 'You do not have permission to do this.');
        return (error && error.message) || t('Не вдалося виконати запит', 'The request failed');
    }

    function fmtDate(value) {
        if (!value) return '';
        var d = new Date(value);
        if (isNaN(d)) return '';
        try { return d.toLocaleString(host.lang() === 'uk' ? 'uk-UA' : undefined, { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' }); }
        catch (e) { return d.toLocaleString(); }
    }

    function kindText(kind) { return kind === 'series' ? t('Серіал', 'Series') : t('Фільм', 'Movie'); }

    function chip(text, cls) { return '<div class="mediaInfoItem mediaInfoText' + (cls ? ' ' + cls : '') + '">' + esc(text) + '</div>'; }

    function posterHtml(url, kind) {
        var safe = /^https:\/\/image\.tmdb\.org\/t\/p\/[A-Za-z0-9_\/.\-]+$/.test(String(url || '')) ? url : '';
        return safe
            ? '<div class="listItemImage t2j-req-poster" style="background-image:url(\'' + esc(safe) + '\')" aria-hidden="true"></div>'
            : icon(kind === 'series' ? 'tv' : 'movie', 'listItemIcon listItemIcon-transparent');
    }

    function openItem(itemId) {
        if (!itemId) return;
        window.location.hash = '#/details?id=' + encodeURIComponent(itemId);
    }

    // "Немає роздачі · наступна перевірка 27.12 10:00" and the like: the state with what explains it.
    function stateDetail(r) {
        var parts = [];
        if (r.State === 'not_found' || r.State === 'error' || r.Reason === 'auto_off') {
            var why = r.Message || (r.Reason !== 'auto_off' ? reasonText(r.Reason) : '');
            if (why) parts.push(why);
            if (r.Reason === 'auto_off') parts.push(reasonText('auto_off'));
            else if (r.NextCheckUtc) parts.push(t('наступна перевірка ', 'next check ') + fmtDate(r.NextCheckUtc));
        } else if (r.State === 'ready' && r.ReadyElsewhere) {
            parts.push(t('у бібліотеці, до якої у вас немає доступу; зверніться до адміністратора', 'in a library you have no access to; ask the administrator'));
        } else if (r.State === 'rejected' && r.Note) {
            parts.push(r.Note);
        } else if (r.State === 'searching' && r.Reason !== 'auto_off') {
            parts.push(t('з\'явиться автоматично, щойно знайдеться перевірена роздача', 'it appears by itself once a verified release is found'));
        }
        return parts.join(' · ');
    }

    // ------------------------------------------------------------------------------------------------------------
    // Configuration (per user, two minutes)
    // ------------------------------------------------------------------------------------------------------------

    function getConfig(force) {
        var uid = host.user();
        if (!uid) return Promise.resolve(null);
        var now = Date.now();
        if (!force && configCache && configCache.user === uid && now - configCache.at < 120000) return configCache.promise;
        var entry = { user: uid, at: now, promise: null };
        entry.promise = api('Requests/Config').catch(function () { if (configCache === entry) configCache = null; return null; });
        configCache = entry;
        return entry.promise;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Search page: "I want to watch"
    // ------------------------------------------------------------------------------------------------------------

    function searchTarget() {
        var page = document.getElementById('searchPage') || document.querySelector('.searchPage');
        if (!page || page.classList.contains('hide')) return null;
        var results = page.querySelector('.searchResults');
        if (results) return results;
        var empty = page.querySelector('.noItemsMessage');
        return empty ? empty.parentNode : page;
    }

    function removeSearchSection() {
        var el = document.getElementById('t2j-req-section');
        if (el) el.remove();
    }

    function resetSearch() {
        searchSeq++;
        if (searchAbort) { try { searchAbort.abort(); } catch (e) { } searchAbort = null; }
        searchQuery = '';
        searchStates = {};
        removeSearchSection();
    }

    function ensureSearchSection() {
        var target = searchTarget();
        if (!target) return null;
        var section = document.getElementById('t2j-req-section');
        if (!section) {
            section = document.createElement('div');
            section.id = 't2j-req-section';
            section.className = 'verticalSection t2j-req-section';
        }
        // Below Jellyfin's own result sections and below the tracker section.
        if (section.parentNode !== target || section.nextElementSibling) target.appendChild(section);
        return section;
    }

    function sectionHtml(title, hint, body) {
        return '<div class="padded-left padded-right">'
            + '<h2 class="sectionTitle sectionTitle-cards">' + esc(title) + '</h2>'
            + (hint ? '<div class="fieldDescription">' + esc(hint) + '</div>' : '')
            + body + '</div>';
    }

    function stateLine(text, isError) {
        return '<div class="fieldDescription t2j-state' + (isError ? ' t2j-state-error' : '') + '" role="status">' + esc(text) + '</div>';
    }

    // Starts (or replaces) the TMDb search for the search page. Only for users who may not search the trackers
    // themselves and only when requests are on; administrators keep their own placeholder block.
    async function search(query) {
        query = String(query || '').trim();
        var mySeq = ++searchSeq;
        if (query.length < 2) { resetSearch(); return; }
        var config = await getConfig();
        if (mySeq !== searchSeq || stopped) return;
        if (!config || !config.Enabled || config.IsAdmin) { removeSearchSection(); return; }
        if (query !== searchQuery) { searchQuery = query; searchStates = {}; }

        var section = ensureSearchSection();
        if (!section) return;
        var title = t('Хочу подивитися', 'I want to watch');
        var hint = t('Знайдіть фільм чи серіал і попросіть його додати. Він з\'явиться в медіатеці сам, щойно знайдеться роздача.',
            'Find a movie or series and ask for it. It shows up in the library by itself once a release is found.');
        section.innerHTML = sectionHtml(title, hint, stateLine(t('Шукаємо в TMDb…', 'Searching TMDb…'), false));

        if (searchAbort) { try { searchAbort.abort(); } catch (e) { } }
        var abort = searchAbort = new AbortController();
        var results;
        try {
            results = await api('Requests/Search?query=' + encodeURIComponent(query), { signal: abort.signal }) || [];
        } catch (error) {
            if (error.name === 'AbortError' || mySeq !== searchSeq) return;
            section.innerHTML = sectionHtml(title, '', stateLine(errorText(error), true));
            return;
        }
        if (mySeq !== searchSeq || stopped) return;
        renderSearch(section, results, config, title, hint);
    }

    function quotaLine(config) {
        if (!config || !config.Limit) return '';
        var left = Math.max(0, config.Limit - (config.Used || 0));
        return t('Залишилось запитів: ' + left + ' з ' + config.Limit + ' за ' + config.Days + ' дн.',
            'Requests left: ' + left + ' of ' + config.Limit + ' per ' + config.Days + ' days');
    }

    function renderSearch(section, results, config, title, hint) {
        if (!results.length) {
            section.innerHTML = sectionHtml(title, hint, stateLine(t('У TMDb нічого не знайдено', 'Nothing found on TMDb'), false));
            return;
        }
        var rows = results.map(function (r, idx) { return searchRowHtml(r, idx); }).join('');
        var quota = quotaLine(config);
        section.innerHTML = sectionHtml(title, hint + (quota ? ' ' + quota : ''), '<div class="paperList t2j-list">' + rows + '</div>');
        var list = section.querySelector('.t2j-list');
        list.addEventListener('click', function (e) {
            var btn = e.target.closest ? e.target.closest('[data-act]') : null;
            var row = e.target.closest ? e.target.closest('[data-idx]') : null;
            var item = row ? results[parseInt(row.getAttribute('data-idx'), 10)] : null;
            if (!item) return;
            if (btn && btn.getAttribute('data-act') === 'request') { request(btn, item, config); return; }
            if (item.ItemId && (!btn || btn.getAttribute('data-act') === 'open')) openItem(item.ItemId);
        });
        list.addEventListener('keydown', function (e) {
            if (e.key !== 'Enter') return;
            var row = e.target.classList && e.target.classList.contains('t2j-req-open') ? e.target : null;
            var item = row ? results[parseInt(row.getAttribute('data-idx'), 10)] : null;
            if (item && item.ItemId) openItem(item.ItemId);
        });
    }

    function searchRowHtml(r, idx) {
        var heading = (r.Title || r.OriginalTitle || '') + (r.Year ? ' (' + r.Year + ')' : '');
        var sep = '<span aria-hidden="true">&middot;</span>';
        var meta = '<span>' + esc(kindText(r.Kind)) + '</span>';
        if (r.OriginalTitle && r.OriginalTitle !== r.Title) meta += sep + '<span class="t2j-ellipsis">' + esc(r.OriginalTitle) + '</span>';
        var state = searchStates[r.Kind + ':' + r.TmdbId] || r.RequestState || '';
        var action;
        if (r.InLibraryAs === 'stream') {
            meta += chip(t('У медіатеці', 'In library'), 't2j-req-chip-ok');
            action = r.ItemId ? actionHtml('open', 'play_arrow', t('Відкрити', 'Open')) : '';
        } else if (state) {
            meta += chip(stateText(state), stateChipClass(state));
            action = r.ItemId ? actionHtml('open', 'open_in_new', t('Відкрити', 'Open')) : actionHtml('done', 'check', t('Запитано', 'Requested'), 'done');
        } else {
            if (r.InLibraryAs === 'placeholder') meta += chip(t('Заглушка', 'Placeholder'), 't2j-req-chip-warn');
            action = actionHtml('request', 'bookmark_add', t('Хочу подивитися', 'I want to watch'));
        }
        var openable = !!r.ItemId;
        return '<div class="listItem listItem-border t2j-row t2j-req-row' + (openable ? ' t2j-req-open' : '') + '" data-idx="' + idx + '"' + (openable ? ' tabindex="0"' : '') + ' data-action="none">'
            + posterHtml(r.PosterUrl, r.Kind)
            + '<div class="listItemBody t2j-body">'
            + '<div class="listItemBodyText t2j-title" title="' + esc(heading) + '">' + esc(heading) + '</div>'
            + '<div class="listItemBodyText secondary t2j-meta">' + meta + '</div>'
            + (r.Overview ? '<div class="listItemBodyText secondary t2j-ph-overview">' + esc(r.Overview) + '</div>' : '')
            + '</div>'
            + '<div class="t2j-actions">' + action + '</div>'
            + '</div>';
    }

    function actionHtml(act, iconName, title, state) {
        return '<button is="paper-icon-button-light" type="button" class="listItemButton paper-icon-button-light t2j-act' + (state === 'done' ? ' t2j-act-done' : '') + '"'
            + ' data-act="' + act + '" data-icon="' + iconName + '" data-title0="' + esc(title) + '"' + (state ? ' data-state="' + state + '"' : '')
            + ' title="' + esc(title) + '" aria-label="' + esc(title) + '">' + icon(iconName) + '</button>';
    }

    async function request(btn, item, config) {
        var key = item.Kind + ':' + item.TmdbId;
        if (searchStates[key] === 'busy' || btn.getAttribute('data-state') === 'busy') return;
        searchStates[key] = 'busy';
        host.setAct(btn, 'busy', t('Надсилаємо…', 'Sending…'));
        try {
            var view = await api('Requests', { method: 'POST', body: JSON.stringify({ Kind: item.Kind, TmdbId: item.TmdbId, PosterUrl: item.PosterUrl || null }) });
            searchStates[key] = (view && view.State) || 'pending';
            item.RequestState = searchStates[key];
            if (view && view.ItemId) item.ItemId = view.ItemId;
            host.setAct(btn, 'done', stateText(searchStates[key]));
            host.toast(view && view.State === 'pending'
                ? t('Запит надіслано. Чекає схвалення адміністратора.', 'Request sent. It waits for the administrator.')
                : t('Запит прийнято: шукаємо роздачу.', 'Request accepted: looking for a release.'), true);
            homeCache = null;
            getConfig(true);
        } catch (error) {
            delete searchStates[key];
            if (error.code === 'in_library') {
                item.InLibraryAs = 'stream';
                host.setAct(btn, 'done', t('У медіатеці', 'In library'));
            } else {
                host.setAct(btn, 'error', errorText(error));
            }
            host.toast(errorText(error), false);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Home page: "My requests"
    // ------------------------------------------------------------------------------------------------------------

    function homeView() {
        var route = window.location.hash || '';
        if (route && !/^(?:#\/?(?:home(?:\.html)?|index(?:\.html)?)?(?:\?|$))/.test(route)) return null;
        var home = document.querySelector('.homePage:not(.hide), #indexPage:not(.hide)');
        return home && !home.closest('.hide') ? home : null;
    }

    function placeHome(home) {
        var container = home.querySelector('.homeSectionsContainer, .sections, .pageContent') || home;
        var anchor = container.querySelector('.t2j-discovery');
        if (anchor) {
            if (homeSection.nextElementSibling !== anchor || homeSection.parentNode !== container) container.insertBefore(homeSection, anchor);
            return;
        }
        var folders = container.querySelector('[data-type="CollectionFolder"], [data-type="UserView"]');
        while (folders && folders.parentElement !== container) folders = folders.parentElement;
        var before = folders ? folders.nextElementSibling : container.firstElementChild;
        if (before !== homeSection) container.insertBefore(homeSection, before);
    }

    function removeHome() {
        if (homeSection) homeSection.remove();
        homeSection = null;
    }

    function checkHome() {
        var home = homeView();
        if (!home || !host.user()) { removeHome(); return; }
        var fresh = homeCache && homeCache.user === host.user() && Date.now() - homeCache.at < 60000;
        if (fresh) { renderHome(home, homeCache.list); return; }
        if (homeLoading) return;
        homeLoading = true;
        var uid = host.user();
        api('Requests').then(function (list) {
            homeCache = { user: uid, at: Date.now(), list: list || [] };
            var current = homeView();
            if (current && !stopped) renderHome(current, homeCache.list);
        }).catch(function () {
            homeCache = { user: uid, at: Date.now(), list: [] };
        }).then(function () { homeLoading = false; });
    }

    function renderHome(home, list) {
        // Only the requests that still matter: open ones, and those that became ready in the last two weeks.
        var cutoff = Date.now() - 14 * 86400000;
        var shown = (list || []).filter(function (r) {
            return r.State !== 'ready' || !r.ReadyUtc || new Date(r.ReadyUtc).getTime() > cutoff;
        });
        if (!shown.length) { removeHome(); return; }
        if (!homeSection || !document.body.contains(homeSection)) {
            homeSection = document.createElement('div');
            homeSection.className = 'verticalSection t2j-myreq';
        }
        placeHome(home);
        // The page watcher calls this several times per view: the same list is not drawn again (focus stays put).
        if (homeSection._t2jList === list && homeSection._t2jShowAll === homeShowAll && homeSection.firstChild) return;
        homeSection._t2jList = list;
        homeSection._t2jShowAll = homeShowAll;
        var visible = homeShowAll ? shown : shown.slice(0, 5);
        var rows = visible.map(function (r, idx) {
            var heading = (r.Title || '') + (r.Year ? ' (' + r.Year + ')' : '');
            var detail = stateDetail(r);
            var actions = '';
            if (r.ItemId) actions += actionHtml('open', r.State === 'ready' ? 'play_arrow' : 'open_in_new', t('Відкрити', 'Open'));
            if (r.State === 'pending' || r.State === 'rejected') actions += actionHtml('withdraw', 'close', r.State === 'pending' ? t('Скасувати запит', 'Withdraw') : t('Прибрати', 'Remove'));
            return '<div class="listItem listItem-border t2j-row t2j-req-row' + (r.ItemId ? ' t2j-req-open' : '') + '" data-idx="' + idx + '"' + (r.ItemId ? ' tabindex="0"' : '') + ' data-action="none">'
                + posterHtml(r.PosterUrl, r.Kind)
                + '<div class="listItemBody t2j-body">'
                + '<div class="listItemBodyText t2j-title" title="' + esc(heading) + '">' + esc(heading) + '</div>'
                + '<div class="listItemBodyText secondary t2j-meta"><span>' + esc(kindText(r.Kind)) + '</span>' + chip(stateText(r.State), stateChipClass(r.State)) + '</div>'
                + (detail ? '<div class="listItemBodyText secondary t2j-req-msg">' + esc(detail) + '</div>' : '')
                + '</div>'
                + '<div class="t2j-actions">' + actions + '</div>'
                + '</div>';
        }).join('');
        var more = shown.length > visible.length
            ? '<button is="emby-button" type="button" class="button-flat emby-button t2j-more" data-more="1"><span>' + esc(t('Показати всі', 'Show all') + ' (' + shown.length + ')') + '</span></button>'
            : '';
        homeSection.innerHTML = '<div class="padded-left padded-right">'
            + '<h2 class="sectionTitle sectionTitle-cards">' + esc(t('Мої запити', 'My requests')) + '</h2>'
            + '<div class="paperList t2j-list">' + rows + '</div>' + more + '</div>';
        var listEl = homeSection.querySelector('.t2j-list');
        listEl.addEventListener('click', function (e) {
            var btn = e.target.closest ? e.target.closest('[data-act]') : null;
            var row = e.target.closest ? e.target.closest('[data-idx]') : null;
            var r = row ? visible[parseInt(row.getAttribute('data-idx'), 10)] : null;
            if (!r) return;
            if (btn && btn.getAttribute('data-act') === 'withdraw') { withdraw(btn, r); return; }
            if (r.ItemId) openItem(r.ItemId);
        });
        listEl.addEventListener('keydown', function (e) {
            if (e.key !== 'Enter' || !e.target.classList || !e.target.classList.contains('t2j-req-open')) return;
            var r = visible[parseInt(e.target.getAttribute('data-idx'), 10)];
            if (r && r.ItemId) openItem(r.ItemId);
        });
        var moreBtn = homeSection.querySelector('[data-more]');
        if (moreBtn) moreBtn.addEventListener('click', function () { homeShowAll = true; renderHome(home, list); });
    }

    async function withdraw(btn, r) {
        if (btn.getAttribute('data-state') === 'busy') return;
        host.setAct(btn, 'busy');
        try {
            await api('Requests/' + encodeURIComponent(r.Id), { method: 'DELETE' });
            homeCache = null;
            getConfig(true);
            checkHome();
        } catch (error) {
            host.setAct(btn, 'error', errorText(error));
            host.toast(errorText(error), false);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Item page: "Why is it not here"
    // ------------------------------------------------------------------------------------------------------------

    function removeWhy() {
        if (why.panel) why.panel.remove();
        why.panel = null;
    }

    // Called by the page watcher for the item page on screen. One request per item and minute; a 204 means there is
    // nothing to explain and nothing is shown.
    function checkItem(page, itemId) {
        if (!page || !itemId) { removeWhy(); return; }
        if (why.itemId !== itemId) {
            removeWhy();
            why = { itemId: itemId, at: 0, data: null, stale: [], loading: false, seq: why.seq + 1, panel: null, polling: 0, stalePolling: 0, takeStates: {}, showAll: false, version: 0 };
        }
        if (!why.loading && Date.now() - why.at > 60000) loadWhy(itemId);
        else if (why.data || why.stale.length) renderWhy(page);
    }

    // Out-of-date releases of this movie or series (administrators only: the route needs elevation). Only the ones
    // with something to say: the server leaves out the current ones; a check failure is not shown.
    async function loadStale(itemId) {
        if (!host.isAdmin) return { items: [], running: false };
        // Whether the user is an administrator may still be resolving right after sign-in: wait for it briefly.
        for (var i = 0; i < 10 && host.isAdmin() === null; i++) await new Promise(function (r) { setTimeout(r, 300); });
        if (host.isAdmin() !== true) return { items: [], running: false };
        try {
            var data = await api('Stale?itemId=' + encodeURIComponent(itemId));
            var items = (data && Array.isArray(data.Items) ? data.Items : []).filter(function (x) { return x.State && x.State !== 'ok' && x.State !== 'error'; });
            return { items: items, running: !!(data && data.Running) };
        } catch (e) { return { items: [], running: false }; }
    }

    async function loadWhy(itemId) {
        var mySeq = why.seq;
        why.loading = true;
        // The out-of-date releases come on their own: the panel does not wait for them (the user's admin state may
        // still be resolving right after sign-in), they are drawn in once they arrive.
        var stalePromise = loadStale(itemId);
        try {
            var data = await api('Items/' + encodeURIComponent(itemId) + '/Availability');
            if (mySeq !== why.seq || stopped) return;
            why.data = data;
            why.version++;
        } catch (error) {
            if (mySeq !== why.seq) return;
            why.data = null;
            why.version++;
        } finally {
            if (mySeq === why.seq) { why.loading = false; why.at = Date.now(); }
        }
        var page = host.itemPage();
        if (page && host.itemId(page) === itemId) renderWhy(page);
        var stale = await stalePromise;
        if (mySeq !== why.seq || stopped) return;
        // Unchanged (the usual case, also for a non-administrator): nothing to draw again.
        if (JSON.stringify(stale.items) === JSON.stringify(why.stale || [])) return;
        why.stale = stale.items;
        why.version++;
        page = host.itemPage();
        if (page && host.itemId(page) === itemId) renderWhy(page);
    }

    // The panel goes at the top of the item's main content (above the overview), never into the header row with
    // the buttons, which is a flex row and would squeeze it into a narrow column on phones.
    function placeWhy(page) {
        var primary = page.querySelector('.detailPageSecondaryContainer .detailPagePrimaryContent') || page.querySelector('.detailPagePrimaryContent');
        if (primary) {
            if (why.panel.parentNode !== primary || primary.firstElementChild !== why.panel) primary.insertBefore(why.panel, primary.firstElementChild);
            return true;
        }
        var ribbon = page.querySelector('.detailRibbon') || (page.querySelector('.mainDetailButtons') || {}).parentNode;
        if (!ribbon || !ribbon.parentNode) return false;
        if (why.panel.previousElementSibling !== ribbon) ribbon.parentNode.insertBefore(why.panel, ribbon.nextSibling);
        return true;
    }

    function renderWhy(page) {
        var data = why.data;
        var stale = why.stale || [];
        if (!data && !stale.length) { removeWhy(); return; }
        if (!why.panel || !document.body.contains(why.panel)) {
            why.panel = document.createElement('div');
            why.panel.className = 'verticalSection detailVerticalSection t2j-why';
            why.panel.setAttribute('role', 'region');
        }
        if (!placeWhy(page)) return;
        // Only an out-of-date release to tell about (the item itself plays): the panel is about the release.
        var heading = data ? t('Чому немає', 'Why it is not here') : t('Стан роздачі', 'Release status');
        why.panel.setAttribute('aria-label', heading);
        // Drawn again only after something changed: the page watcher calls this several times per view.
        if (why.panel._t2jVersion === why.version && why.panel.firstChild) return;
        why.panel._t2jVersion = why.version;
        if (!data) {
            why.panel.innerHTML = '<h2 class="sectionTitle">' + esc(heading) + '</h2>' + staleHtml(stale, false);
            bindWhy(page, null);
            return;
        }

        var w = data.Watch || null;
        var lines = [];
        var isSeries = data.Kind === 'series';
        if (data.IsPlaceholder) {
            lines.push(isSeries
                ? t('Серіал поки лише заглушкою: серій ще немає.', 'The series is only a placeholder: no episodes yet.')
                : t('Фільм поки лише заглушкою: роздачі ще немає.', 'The movie is only a placeholder: no release yet.'));
        }
        if (isSeries && data.MissingCount > 0 && w && w.Missing && w.Missing.length) {
            var missing = w.Missing.slice(0, 8).join(', ') + (w.Missing.length > 8 ? '…' : '');
            lines.push(t('Бракує серій (' + data.MissingCount + '): ', 'Missing episodes (' + data.MissingCount + '): ') + missing);
        }
        if (w && w.Message) lines.push(w.Message);
        var times = [];
        if (w && w.LastCheckedUtc) times.push(t('остання перевірка ', 'last check ') + fmtDate(w.LastCheckedUtc));
        if (w && w.NextCheckUtc && data.AutoSearch !== false) times.push(t('наступна ', 'next ') + fmtDate(w.NextCheckUtc));
        if (w && (w.WaitingSinceUtc || w.MissingSinceUtc)) times.unshift(t('чекаємо з ', 'waiting since ') + fmtDate(w.WaitingSinceUtc || w.MissingSinceUtc));
        if (times.length) lines.push(times.join(' · '));
        if (!w) {
            lines.push(data.AutoSearch
                ? t('Автоматична перевірка ще не дивилась на нього; вона пройде за розкладом.', 'The automatic check has not looked at it yet; it runs on schedule.')
                : t('Автоматичний пошук для нього вимкнено в налаштуваннях Torr2Jelly.', 'Automatic search is off for it in the Torr2Jelly settings.'));
        } else if (data.AutoSearch === false && data.IsAdmin) {
            lines.push(t('Автоматичний пошук вимкнено в налаштуваннях Torr2Jelly.', 'Automatic search is off in the Torr2Jelly settings.'));
        }
        var req = data.Request;
        if (req) {
            var who = req.Mine ? t('ваш запит', 'your request') : (req.UserName ? t('запит від ', 'requested by ') + req.UserName : t('запит', 'request'));
            lines.push(who.charAt(0).toUpperCase() + who.slice(1) + ': ' + stateText(req.State).toLowerCase() + (req.Note ? ' · ' + req.Note : ''));
        }

        var html = '<h2 class="sectionTitle">' + esc(t('Чому немає', 'Why it is not here')) + '</h2>'
            + '<div class="t2j-why-lines">' + lines.map(function (l) { return '<div class="fieldDescription">' + esc(l) + '</div>'; }).join('') + '</div>';

        var actions = '';
        if (data.IsAdmin) {
            var running = data.Running || why.polling > 0;
            actions += buttonHtml('check', running ? 'hourglass_empty' : 'refresh', running ? t('Перевіряю…', 'Checking…') : t('Перевірити зараз', 'Check now'), 'raised', running);
            actions += buttonHtml('manual', 'search', t('Шукати вручну', 'Search by hand'), 'button-flat');
        } else if (!req && data.IsPlaceholder && data.TmdbId && data.RequestsEnabled !== false) {
            actions += buttonHtml('request', 'bookmark_add', t('Хочу подивитися', 'I want to watch'), 'raised');
        }
        if (actions) html += '<div class="t2j-why-actions">' + actions + '</div>';

        if (stale.length) html += staleHtml(stale, true);
        if (data.IsAdmin && w) html += candidatesHtml(w, isSeries);
        why.panel.innerHTML = html;
        bindWhy(page, data);
    }

    function staleStateText(state) {
        var map = {
            suspect: t('підозра: стежу уважніше', 'suspicious: watched more closely'),
            stale: t('неактуальна: шукаю заміну', 'out of date: a replacement is being looked for'),
            no_replacement: t('неактуальна: заміни не знайшлося', 'out of date: no replacement found'),
            version_added: t('додано іншу версію; стара піде, коли трекер підтвердить, що її більше немає', 'another version added; the old one goes once the tracker confirms it is dead'),
            watched: t('неактуальна, але всі вже подивились: заміну не завантажую', 'out of date, but everyone has watched it: no replacement is fetched'),
            replaced: t('замінено', 'replaced')
        };
        return map[state] || state || '';
    }

    function staleSignalText(code) {
        var map = {
            tracker_unregistered: t('трекер більше не знає цей торент', 'the tracker no longer knows this torrent'),
            tracker_frozen: t('трекер закрив роздачу або злив її з іншою', 'the tracker closed or merged the release'),
            tracker_pending: t('роздача чекає перевірки модератором трекера', 'the release is waiting for the tracker\'s moderation'),
            reuploaded: t('на сторінці роздачі вже інший торент', 'the release\'s page has another torrent now'),
            missing: t('роздачі більше не видно в пошуку трекера', 'the release no longer shows up in the tracker\'s search'),
            no_seeders: t('давно немає сідів', 'no seeders for a long time')
        };
        return map[code] || code || '';
    }

    // The out-of-date releases of the item: state, why (in plain words), when, and "check now" / "start over".
    function staleHtml(items, withTitle) {
        var html = withTitle ? '<h3 class="sectionTitle" style="font-size:1.05em;margin:1em 0 .3em;">' + esc(t('Неактуальні роздачі', 'Out-of-date releases')) + '</h3>' : '';
        items.forEach(function (x) {
            var lines = [];
            var eps = Array.isArray(x.Episodes) && x.Episodes.length
                ? ' · ' + (x.Episodes.length <= 4 ? x.Episodes.join(', ') : x.Episodes.slice(0, 3).join(', ') + ' … ' + x.Episodes[x.Episodes.length - 1])
                : '';
            lines.push('<div class="fieldDescription"><strong>' + esc(staleStateText(x.State)) + '</strong></div>');
            if (x.ReleaseTitle) lines.push('<div class="fieldDescription">' + esc(x.ReleaseTitle + eps) + '</div>');
            var reasons = (x.Signals || []).map(staleSignalText).filter(Boolean);
            if (reasons.length) lines.push('<div class="fieldDescription">' + esc(reasons.join('; ')) + '</div>');
            if (x.Message) lines.push('<div class="fieldDescription">' + esc(x.Message) + '</div>');
            if (x.NewTitle && (x.State === 'version_added' || x.State === 'replaced')) lines.push('<div class="fieldDescription">' + esc(t('нова: ', 'new: ') + x.NewTitle) + '</div>');
            var times = [];
            if (x.FirstStaleUtc) times.push(t('з ', 'since ') + fmtDate(x.FirstStaleUtc));
            if (x.LastCheckedUtc) times.push(t('перевірено ', 'checked ') + fmtDate(x.LastCheckedUtc));
            if (x.NextCheckUtc && x.State !== 'replaced') times.push(t('наступна ', 'next ') + fmtDate(x.NextCheckUtc));
            if (times.length) lines.push('<div class="fieldDescription">' + esc(times.join(' · ')) + '</div>');
            html += '<div class="t2j-why-lines t2j-why-stale">' + lines.join('') + '</div>';
            if (x.State !== 'replaced') {
                var busy = why.stalePolling > 0;
                html += '<div class="t2j-why-actions">'
                    + '<button is="emby-button" type="button" class="emby-button raised" data-why-stale-check="' + esc(x.Hash) + '"' + (busy ? ' disabled' : '') + '>' + icon(busy ? 'hourglass_empty' : 'refresh', 't2j-btn-icon') + '<span>' + esc(busy ? t('Перевіряю…', 'Checking…') : t('Перевірити зараз', 'Check now')) + '</span></button>'
                    + '<button is="emby-button" type="button" class="emby-button button-flat" data-why-stale-reset="' + esc(x.Hash) + '">' + icon('restart_alt', 't2j-btn-icon') + '<span>' + esc(t('Почати спочатку', 'Start over')) + '</span></button>'
                    + '</div>';
            }
        });
        return html;
    }

    // "Check now" of an out-of-date release: a check of this item in the background, followed while it is on screen.
    async function staleCheck(btn, hash) {
        var itemId = why.itemId, mySeq = why.seq;
        btn.disabled = true;
        try {
            var res = await fetch(host.url('Plugins/Torr2Jelly/Stale/Check?hash=' + encodeURIComponent(hash)), { method: 'POST', headers: host.auth() });
            if (res.status === 409) host.toast(t('Перевірка вже йде; дочекаємось її.', 'A check is already running; waiting for it.'), true);
            else if (!res.ok) {
                var body = await res.json().catch(function () { return {}; });
                host.toast((body && body.error) || ('HTTP ' + res.status), false);
                btn.disabled = false;
                return;
            }
        } catch (e) { host.toast(e.message, false); btn.disabled = false; return; }
        why.stalePolling = 1;
        why.version++;
        var page = host.itemPage();
        if (page) renderWhy(page);
        for (var i = 0; i < 60 && mySeq === why.seq && !stopped; i++) {
            await new Promise(function (resolve) { setTimeout(resolve, 4000); });
            if (mySeq !== why.seq || stopped) break;
            var result = await loadStale(itemId);
            if (mySeq !== why.seq) return;
            why.stale = result.items;
            why.version++;
            if (!result.running) break;
        }
        if (mySeq !== why.seq) return;
        why.stalePolling = 0;
        why.version++;
        page = host.itemPage();
        if (page) renderWhy(page);
    }

    async function staleReset(btn, hash) {
        var mySeq = why.seq;
        btn.disabled = true;
        try {
            var res = await fetch(host.url('Plugins/Torr2Jelly/Stale/Reset?hash=' + encodeURIComponent(hash)), { method: 'POST', headers: host.auth() });
            if (!res.ok && res.status !== 404) throw new Error('HTTP ' + res.status);
            host.toast(t('У наступному прогоні її перевірять з нуля.', 'It is looked at from scratch in the next run.'), true);
            var result = await loadStale(why.itemId);
            if (mySeq !== why.seq) return;
            why.stale = result.items;
            why.version++;
            var page = host.itemPage();
            if (page) renderWhy(page);
        } catch (e) { host.toast(e.message, false); btn.disabled = false; }
    }

    function buttonHtml(act, iconName, text, cls, disabled) {
        return '<button is="emby-button" type="button" class="emby-button ' + cls + '" data-why="' + act + '"' + (disabled ? ' disabled' : '') + '>'
            + icon(iconName, 't2j-btn-icon') + '<span>' + esc(text) + '</span></button>';
    }

    function candidatesHtml(w, isSeries) {
        var list = Array.isArray(w.Candidates) ? w.Candidates : [];
        var counts = w.RejectionCounts && typeof w.RejectionCounts === 'object' ? w.RejectionCounts : null;
        var html = '';
        if (counts && Object.keys(counts).length) {
            // Keys keep the server's codes (normalize() capitalised them): undo that for the lookup.
            html += '<div class="t2j-why-counts">' + Object.keys(counts).sort(function (a, b) { return counts[b] - counts[a]; }).map(function (k) {
                var code = k.charAt(0).toLowerCase() + k.slice(1);
                return chip(rejectionText(code) + ': ' + counts[k], 't2j-why-reject');
            }).join('') + '</div>';
        }
        if (!list.length) return html;
        var visible = why.showAll ? list : list.slice(0, 6);
        html += '<h3 class="sectionTitle" style="font-size:1.05em;margin:1em 0 .3em;">' + esc(t('Кандидати останньої перевірки', 'Candidates of the last check'))
            + (w.LastCandidatesUtc ? ' <span class="secondaryText">· ' + esc(fmtDate(w.LastCandidatesUtc)) + '</span>' : '') + '</h3>';
        html += '<div class="paperList t2j-list">' + visible.map(function (c, idx) {
            var item = {
                Title: c.Title, Indexer: c.Indexer, Seeders: c.Seeders, IsFreeleech: c.IsFreeleech, Labels: c.Labels,
                SizeFormatted: host.formatSize(c.Size)
            };
            var extra = '';
            if (c.Picked) extra += chip(t('взято', 'taken'), 't2j-req-chip-ok');
            else if (!c.Rejection) extra += chip(t('підходить', 'acceptable'), 't2j-chip-primary');
            if (typeof c.Score === 'number') extra += chip(t('бал ', 'score ') + (Math.round(c.Score * 10) / 10), '');
            var reason = c.Rejection ? '<div class="listItemBodyText secondary t2j-why-reason t2j-why-reject">' + esc(rejectionText(c.Rejection) + (c.RejectionDetail ? ': ' + c.RejectionDetail : '')) + '</div>' : '';
            var act = host.pickLink(c) && !c.Picked ? host.actionButton('take', idx, 'add', t('Взяти цей', 'Take this one')) : '';
            return host.releaseRow(item, idx, act, extra, isSeries ? 'tv' : 'movie', reason);
        }).join('') + '</div>';
        if (list.length > visible.length) {
            html += '<button is="emby-button" type="button" class="button-flat emby-button t2j-more" data-why="more"><span>' + esc(t('Показати всі', 'Show all') + ' (' + list.length + ')') + '</span></button>';
        }
        return html;
    }

    function bindWhy(page, data) {
        var panel = why.panel;
        panel.querySelectorAll('[data-why-stale-check]').forEach(function (btn) {
            btn.addEventListener('click', function () { if (!btn.disabled) staleCheck(btn, btn.getAttribute('data-why-stale-check')); });
        });
        panel.querySelectorAll('[data-why-stale-reset]').forEach(function (btn) {
            btn.addEventListener('click', function () { if (!btn.disabled) staleReset(btn, btn.getAttribute('data-why-stale-reset')); });
        });
        if (!data) return;
        panel.querySelectorAll('[data-why]').forEach(function (btn) {
            btn.addEventListener('click', function () {
                var act = btn.getAttribute('data-why');
                if (act === 'check') checkNow(btn);
                else if (act === 'manual') host.openItemDialog(data.Kind, data.ItemId, btn);
                else if (act === 'request') requestFromItem(btn, data);
                else if (act === 'more') { why.showAll = true; why.version++; renderWhy(page); }
            });
        });
        var list = panel.querySelector('.t2j-list');
        if (list) {
            // Bring take buttons in line with what happened to them (a re-render keeps a busy/done state).
            list.querySelectorAll('.t2j-act[data-act="take"]').forEach(function (btn) {
                var c = currentCandidates()[parseInt(btn.getAttribute('data-idx'), 10)];
                var state = c ? why.takeStates[host.pickLink(c)] : null;
                if (state) host.setAct(btn, state, state === 'done' ? t('Додано', 'Added') : (state === 'busy' ? t('Додаємо…', 'Adding…') : ''));
            });
            list.addEventListener('click', function (e) {
                var btn = e.target.closest ? e.target.closest('.t2j-act[data-act="take"]') : null;
                if (!btn) return;
                var c = currentCandidates()[parseInt(btn.getAttribute('data-idx'), 10)];
                if (c) take(btn, c, data);
            });
        }
    }

    function currentCandidates() {
        var w = why.data && why.data.Watch;
        return w && Array.isArray(w.Candidates) ? w.Candidates : [];
    }

    async function checkNow(btn) {
        if (!why.data) return;
        var itemId = why.data.ItemId, mySeq = why.seq;
        btn.disabled = true;
        try {
            var res = await fetch(host.url('Plugins/Torr2Jelly/Episodes/Check?itemId=' + encodeURIComponent(itemId)), { method: 'POST', headers: host.auth() });
            if (!res.ok && res.status !== 409) {
                var body = await res.json().catch(function () { return {}; });
                host.toast((body && body.error) || ('HTTP ' + res.status), false);
                btn.disabled = false;
                return;
            }
            if (res.status === 409) host.toast(t('Перевірка вже йде; дочекаємось її.', 'A check is already running; waiting for it.'), true);
        } catch (e) {
            host.toast(e.message, false);
            btn.disabled = false;
            return;
        }
        // Follow the check until it is done (every 4 s, at most 4 minutes, only while this item is on screen).
        why.polling = 1;
        why.version++;
        var page = host.itemPage();
        if (page) renderWhy(page);
        for (var i = 0; i < 60 && mySeq === why.seq && !stopped; i++) {
            await new Promise(function (resolve) { setTimeout(resolve, 4000); });
            if (mySeq !== why.seq || stopped || !why.panel || !document.body.contains(why.panel)) break;
            try {
                var data = await api('Items/' + encodeURIComponent(itemId) + '/Availability');
                if (mySeq !== why.seq) return;
                why.data = data;
                why.at = Date.now();
                why.version++;
                if (!data || !data.Running) break;
            } catch (e) { break; }
        }
        if (mySeq !== why.seq) return;
        why.polling = 0;
        why.version++;
        page = host.itemPage();
        if (!why.data) {
            if (!why.stale.length) removeWhy(); else if (page) renderWhy(page);
            host.toast(t('Готово: роздачу додано.', 'Done: a release was added.'), true);
            host.refreshItem(itemId);
        } else if (page) {
            renderWhy(page);
        }
    }

    async function take(btn, c, data) {
        var link = host.pickLink(c);
        if (!link || why.takeStates[link] === 'busy' || why.takeStates[link] === 'done') return;
        if (c.Rejection && !window.confirm(t('Цю роздачу відхилено: ', 'This release was rejected: ') + rejectionText(c.Rejection)
            + (c.RejectionDetail ? ' (' + c.RejectionDetail + ')' : '') + '.\n' + t('Все одно взяти?', 'Take it anyway?') + '\n\n' + c.Title)) return;
        why.takeStates[link] = 'busy';
        host.setAct(btn, 'busy', t('Додаємо…', 'Adding…'));
        var isSeries = data.Kind === 'series';
        var path = 'Items/' + encodeURIComponent(data.ItemId) + (isSeries ? '/SeriesTorrent' : '/AlternateStream');
        var body = isSeries
            ? { Link: link, TorrentTitle: c.Title || '' }
            : { Link: link, Tracker: c.Indexer || 'Torrent', Seeders: parseInt(c.Seeders, 10) || 0, TorrentTitle: c.Title || '', ReplaceExisting: false };
        try {
            var result = await api(path, { method: 'POST', body: JSON.stringify(body) });
            var failed = isSeries && result && result.Success === false && !result.Pending;
            why.takeStates[link] = failed ? 'error' : 'done';
            host.setAct(btn, why.takeStates[link], failed ? (result.Message || '') : t('Додано', 'Added'));
            host.toast(failed ? (result.Message || t('Не вдалося додати', 'Could not add it'))
                : (isSeries && result && result.Pending ? t('Торент додано; серії з\'являться за кілька хвилин.', 'Torrent added; the episodes follow in a few minutes.')
                    : t('Роздачу додано.', 'Release added.')), !failed);
            if (!failed) { why.at = 0; host.refreshItem(data.ItemId); }
        } catch (error) {
            why.takeStates[link] = 'error';
            host.setAct(btn, 'error', errorText(error));
            host.toast(errorText(error), false);
        }
    }

    async function requestFromItem(btn, data) {
        btn.disabled = true;
        try {
            var view = await api('Requests', { method: 'POST', body: JSON.stringify({ Kind: data.Kind, TmdbId: data.TmdbId }) });
            data.Request = view;
            why.version++;
            host.toast(view && view.State === 'pending'
                ? t('Запит надіслано. Чекає схвалення адміністратора.', 'Request sent. It waits for the administrator.')
                : t('Запит прийнято: шукаємо роздачу.', 'Request accepted: looking for a release.'), true);
            homeCache = null;
            getConfig(true);
        } catch (error) {
            host.toast(errorText(error), false);
            btn.disabled = false;
        }
        var page = host.itemPage();
        if (page) renderWhy(page);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------------------------------------------------

    function check() {
        if (stopped) return;
        checkHome();
        // The search section follows the search page; it is dropped as soon as that page is gone.
        if (!searchTarget()) { if (searchQuery) resetSearch(); }
        else {
            var section = document.getElementById('t2j-req-section');
            if (section) ensureSearchSection();
        }
    }

    function dispose() {
        stopped = true;
        resetSearch();
        removeHome();
        removeWhy();
        if (style.parentNode) style.parentNode.removeChild(style);
    }

    return {
        check: check,
        search: search,
        resetSearch: resetSearch,
        checkItem: checkItem,
        leaveItem: function () { removeWhy(); why.itemId = null; why.seq++; },
        dispose: dispose
    };
};
