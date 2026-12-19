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

    function minutesOf(timeValue, fallback) {
        var parts = (timeValue || '').split(':');
        var hours = parseInt(parts[0], 10);
        var minutes = parseInt(parts[1], 10);
        if (isNaN(hours) || isNaN(minutes)) {
            return fallback;
        }
        return hours * 60 + minutes;
    }

    function timeValue(minuteOfDay) {
        var minutes = minuteOfDay || 0;
        var hours = Math.floor(minutes / 60);
        var rest = minutes % 60;
        return String(hours).padStart(2, '0') + ':' + String(rest).padStart(2, '0');
    }

    function renderState(state) {
        var line = el('jellyplayMaintenanceState');
        if (!state) {
            line.textContent = '';
            return;
        }
        if (state.active) {
            line.textContent = fmt('MaintenanceStateActive', 'Maintenance active') +
                ' — ' + (state.message || '') +
                ' (' + fmt('MaintenanceStateLocked', '{0} accounts locked', String(state.lockedCount || 0)) + ')';
        } else {
            line.textContent = fmt('MaintenanceStateInactive', 'No maintenance window is active');
        }
        el('jellyplayMaintenanceEnabled').checked = state.mode !== null && state.active !== undefined && !!state.enabled;
        if (state.mode === 'daily') {
            el('jellyplayMaintenanceMode').value = 'daily';
            el('jellyplayMaintenanceDailyStart').value = timeValue(state.dailyStartMinute);
            el('jellyplayMaintenanceDailyEnd').value = timeValue(state.dailyEndMinute);
        }
        if (state.lockMode) {
            el('jellyplayMaintenanceLockMode').value = state.lockMode;
        }
        if (state.endsAt) {
            var end = new Date(state.endsAt);
            el('jellyplayMaintenanceEndsAt').value = end.toISOString().slice(0, 16);
        }
    }

    function load() {
        apiGet('jellyplay/maintenance').then(function (result) {
            renderState(result && result.state);
        }).catch(function (err) {
            alertText('MaintenanceLoadFailed', 'Could not load maintenance state', err);
        });
    }

    function save() {
        var endsRaw = el('jellyplayMaintenanceEndsAt').value;
        var body = {
            enabled: el('jellyplayMaintenanceEnabled').checked,
            mode: el('jellyplayMaintenanceMode').value,
            message: el('jellyplayMaintenanceMessage').value,
            endsAt: endsRaw ? new Date(endsRaw).getTime() : null,
            dailyStartMinute: minutesOf(el('jellyplayMaintenanceDailyStart').value, 0),
            dailyEndMinute: minutesOf(el('jellyplayMaintenanceDailyEnd').value, 480),
            lockMode: el('jellyplayMaintenanceLockMode').value,
            userIds: el('jellyplayMaintenanceUsers').value.split(',').map(function (part) {
                return part.trim();
            }).filter(function (part) {
                return part.length > 0;
            })
        };
        apiPost('jellyplay/maintenance', body).then(function (result) {
            renderState(result && result.state);
            alertText('MaintenanceSaved', 'Maintenance window saved');
        }).catch(function (err) {
            alertText('MaintenanceSaveFailed', 'Could not save the maintenance window', err);
        });
    }

    function clearWindow() {
        apiPost('jellyplay/maintenance/clear', {}).then(function (result) {
            renderState(result && result.state);
            alertText('MaintenanceCleared', 'Maintenance cleared — accounts restored');
        }).catch(function (err) {
            alertText('MaintenanceClearFailed', 'Could not clear maintenance', err);
        });
    }

    el('jellyplayMaintenanceSave').addEventListener('click', save);
    el('jellyplayMaintenanceClear').addEventListener('click', clearWindow);

    applyStrings().then(load);
})();
