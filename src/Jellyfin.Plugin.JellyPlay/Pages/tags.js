(function () {
    'use strict';

    // Page logic only — the api/i18n surface is jellyplay-common.js
    // (window.JellyPlayCommon): auth, fetch wrappers, error extraction, fmt.
    var common = window.JellyPlayCommon;
    var fmt = common.fmt;
    var alertFmt = common.alertFmt;
    var alertText = common.alertText;
    var apiGet = common.apiGet;
    var apiPost = common.apiPost;
    var applyStrings = common.applyStrings;

    function el(id) {
        return document.getElementById(id);
    }

    function renderStats(feed, overrides) {
        var line = el('jellyplayTagCacheState');
        if (!feed) {
            line.textContent = '';
            return;
        }
        var overrideCount = overrides && overrides.overrides ? overrides.overrides.length : 0;
        line.textContent = fmt('TagCacheStats', 'Cache head revision {0}, filter revision {1}, {2} admin look overrides') +
            ' — ' + fmt('TagCacheStatsValues', '{0} / {1} / {2}',
                String(feed.headRevision || 0), String(feed.filterRevision || '-'), String(overrideCount));
    }

    function load() {
        var feedPromise = apiGet('jellyplay/tag-cache/admin?limit=1&facets=1');
        var overridesPromise = apiGet('jellyplay/tag-cache/look-overrides');
        Promise.all([feedPromise, overridesPromise]).then(function (results) {
            renderStats(results[0], results[1]);
        }).catch(function (err) {
            alertText('TagCacheLoadFailed', 'Could not load tag cache state', err);
        });
    }

    function rebuild() {
        apiPost('jellyplay/tag-cache/rebuild', {}).then(function (result) {
            alertFmt('TagCacheRebuilt', 'Tag cache rebuilt: {0} entries', String(result && result.built || 0));
            load();
        }).catch(function (err) {
            alertText('TagCacheRebuildFailed', 'Tag cache rebuild failed', err);
        });
    }

    el('jellyplayTagCacheRebuild').addEventListener('click', rebuild);

    applyStrings().then(load);
})();
