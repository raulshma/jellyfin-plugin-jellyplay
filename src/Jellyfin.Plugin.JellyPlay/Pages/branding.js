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
    var apiPut = common.apiPut;
    var applyStrings = common.applyStrings;

    function el(id) {
        return document.getElementById(id);
    }

    function renderState(branding) {
        if (!branding) {
            el('jellyplayBrandingState').textContent = '';
            return;
        }
        el('jellyplayBrandingEnabled').checked = !!branding.enabled;
        el('jellyplayBrandingLogo').value = branding.logoUrl || '';
        el('jellyplayBrandingSplash').value = branding.splashUrl || '';
        el('jellyplayBrandingBanner').value = branding.bannerUrl || '';
        el('jellyplayBrandingName').value = branding.serverName || '';
        el('jellyplayBrandingState').textContent = branding.enabled
            ? fmt('BrandingStateOn', 'Branding is enabled')
            : fmt('BrandingStateOff', 'Branding is off');
    }

    function load() {
        apiGet('jellyplay/branding').then(function (result) {
            renderState(result && result.branding);
        }).catch(function (err) {
            alertText('BrandingLoadFailed', 'Could not load branding', err);
        });
    }

    function save() {
        var body = {
            enabled: el('jellyplayBrandingEnabled').checked,
            logoUrl: el('jellyplayBrandingLogo').value.trim(),
            splashUrl: el('jellyplayBrandingSplash').value.trim(),
            bannerUrl: el('jellyplayBrandingBanner').value.trim(),
            serverName: el('jellyplayBrandingName').value.trim()
        };
        apiPut('jellyplay/branding', body).then(function (result) {
            renderState(result && result.branding);
            alertText('BrandingSaved', 'Branding saved');
        }).catch(function (err) {
            alertText('BrandingSaveFailed', 'Could not save branding', err);
        });
    }

    function invalidate() {
        apiPost('jellyplay/admin/cache/invalidate', {}).then(function (result) {
            alertFmt('CacheInvalidated', 'Client caches cleared (epoch {0})', String(result && result.epoch || 0));
        }).catch(function (err) {
            alertText('CacheInvalidateFailed', 'Could not clear client caches', err);
        });
    }

    el('jellyplayBrandingSave').addEventListener('click', save);
    el('jellyplayCacheInvalidate').addEventListener('click', invalidate);

    applyStrings().then(load);
})();
