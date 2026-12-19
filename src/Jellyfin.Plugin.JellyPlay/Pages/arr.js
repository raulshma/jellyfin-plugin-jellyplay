(function () {
    'use strict';

    // Page logic only — the api/i18n surface is jellyplay-common.js
    // (window.JellyPlayCommon): auth, fetch wrappers, error extraction, fmt.
    var common = window.JellyPlayCommon;
    var strings = common.strings;
    var fmt = common.fmt;
    var alertFmt = common.alertFmt;
    var alertText = common.alertText;
    var apiGet = common.apiGet;
    var apiPost = common.apiPost;
    var apiDelete = common.apiDelete;
    var applyStrings = common.applyStrings;

    var editingServerId = 0;
    var servers = [];
    var mappings = [];

    function el(id) {
        return document.getElementById(id);
    }

    function serverName(serverId) {
        var found = null;
        servers.forEach(function (server) {
            if (server.id === serverId) {
                found = server;
            }
        });
        return found ? found.name : String(serverId);
    }

    function button(labelKey, fallback, onClick) {
        var btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'raised emby-button';
        btn.textContent = fmt(labelKey, fallback);
        btn.addEventListener('click', onClick);
        return btn;
    }

    // ── servers ──

    function renderServers() {
        var body = el('jellyplayArrServerBody');
        body.innerHTML = '';
        servers.forEach(function (server) {
            var row = document.createElement('tr');
            [server.kind, server.name, server.baseUrl,
             server.enabled ? fmt('ArrStateEnabled', 'Yes') : fmt('ArrStateDisabled', 'No'),
             server.hasApiKey ? fmt('ArrStateEnabled', 'Yes') : fmt('ArrStateDisabled', 'No')
            ].forEach(function (value) {
                var cell = document.createElement('td');
                cell.textContent = value;
                row.appendChild(cell);
            });

            var actions = document.createElement('td');
            actions.appendChild(button('ArrProbeServer', 'Probe', function () {
                apiGet('jellyplay/arr/servers/' + server.id + '/status').then(function (probe) {
                    if (probe && probe.reachable) {
                        alertFmt('ArrMsgProbeOk', 'Reachable (HTTP {0}).', probe.statusCode);
                    } else {
                        alertText('ArrMsgProbeFail', 'Unreachable.');
                    }
                }).catch(function (error) {
                    alertFmt('MsgLoadFailed', 'Failed to load: {0}', error.message || error);
                });
            }));
            actions.appendChild(button('ArrEditServer', 'Edit', function () {
                startEditServer(server);
            }));
            actions.appendChild(button('ArrDeleteServer', 'Delete', function () {
                apiDelete('jellyplay/arr/servers/' + server.id).then(function () {
                    alertText('ArrMsgDeleted', 'Deleted.');
                    load();
                }).catch(function (error) {
                    alertFmt('MsgLoadFailed', 'Failed to load: {0}', error.message || error);
                });
            }));
            row.appendChild(actions);
            body.appendChild(row);
        });
        el('jellyplayArrServerEmpty').style.display = servers.length > 0 ? 'none' : '';

        var select = el('jellyplayArrMappingServer');
        select.innerHTML = '';
        servers.forEach(function (server) {
            var option = document.createElement('option');
            option.value = server.id;
            option.textContent = server.name;
            select.appendChild(option);
        });
    }

    function startEditServer(server) {
        editingServerId = server.id;
        el('jellyplayArrKind').value = server.kind;
        el('jellyplayArrName').value = server.name;
        el('jellyplayArrBaseUrl').value = server.baseUrl;
        el('jellyplayArrApiKey').value = '';
        el('jellyplayArrEnabled').checked = !!server.enabled;
        el('jellyplayArrServerFormTitle').textContent = fmt('ArrEditServerTitle', 'Edit server');
    }

    function resetServerForm() {
        editingServerId = 0;
        el('jellyplayArrName').value = '';
        el('jellyplayArrBaseUrl').value = '';
        el('jellyplayArrApiKey').value = '';
        el('jellyplayArrEnabled').checked = true;
        el('jellyplayArrServerFormTitle').textContent = fmt('ArrNewServer', 'Add server');
    }

    function saveServer() {
        apiPost('jellyplay/arr/servers', {
            id: editingServerId,
            kind: el('jellyplayArrKind').value,
            name: el('jellyplayArrName').value,
            baseUrl: el('jellyplayArrBaseUrl').value,
            apiKey: el('jellyplayArrApiKey').value || null,
            enabled: el('jellyplayArrEnabled').checked
        }).then(function () {
            alertText('ArrMsgSaved', 'Saved.');
            resetServerForm();
            load();
        }).catch(function (error) {
            alertFmt('MsgLoadFailed', 'Failed to load: {0}', error.message || error);
        });
    }

    // ── path mappings ──

    function renderMappings() {
        var body = el('jellyplayArrMappingBody');
        body.innerHTML = '';
        mappings.forEach(function (mapping) {
            var row = document.createElement('tr');
            [serverName(mapping.serverId), mapping.jellyfinPath, mapping.arrPath].forEach(function (value) {
                var cell = document.createElement('td');
                cell.textContent = value;
                row.appendChild(cell);
            });

            var actions = document.createElement('td');
            actions.appendChild(button('ArrDeleteMapping', 'Delete', function () {
                apiDelete('jellyplay/arr/pathMappings/' + mapping.id).then(function () {
                    alertText('ArrMsgDeleted', 'Deleted.');
                    load();
                }).catch(function (error) {
                    alertFmt('MsgLoadFailed', 'Failed to load: {0}', error.message || error);
                });
            }));
            row.appendChild(actions);
            body.appendChild(row);
        });
        el('jellyplayArrMappingEmpty').style.display = mappings.length > 0 ? 'none' : '';
    }

    function saveMapping() {
        apiPost('jellyplay/arr/pathMappings', {
            serverId: Number(el('jellyplayArrMappingServer').value),
            jellyfinPath: el('jellyplayArrJellyfinPath').value,
            arrPath: el('jellyplayArrArrPath').value
        }).then(function () {
            alertText('ArrMsgSaved', 'Saved.');
            el('jellyplayArrJellyfinPath').value = '';
            el('jellyplayArrArrPath').value = '';
            load();
        }).catch(function (error) {
            alertFmt('MsgLoadFailed', 'Failed to load: {0}', error.message || error);
        });
    }

    // ── load ──

    function load() {
        apiGet('jellyplay/arr/servers').then(function (response) {
            servers = (response && response.servers) || [];
            renderServers();
        }).catch(function (error) {
            alertFmt('MsgLoadFailed', 'Failed to load: {0}', error.message || error);
        });
        apiGet('jellyplay/arr/pathMappings').then(function (response) {
            mappings = (response && response.mappings) || [];
            renderMappings();
        }).catch(function (error) {
            alertFmt('MsgLoadFailed', 'Failed to load: {0}', error.message || error);
        });
    }

    // ── wiring ──

    applyStrings().then(function () {
        load();
    });

    el('jellyplayArrServerSave').addEventListener('click', saveServer);
    el('jellyplayArrServerReset').addEventListener('click', resetServerForm);
    el('jellyplayArrMappingSave').addEventListener('click', saveMapping);
})();
