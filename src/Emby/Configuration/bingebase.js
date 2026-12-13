define(['baseView', 'loading', 'emby-input', 'emby-button', 'emby-checkbox', 'emby-scroller'], function (BaseView, loading) {
    'use strict';

    var pluginId = '5e2c9b47-1d8a-4f36-a0c4-7b93e1f2d658';

    function api(method, path) {
        var options = { type: method, url: ApiClient.getUrl('Bingebase/' + path) };
        if (method === 'GET' || path.slice(-5) === '/Link' && method === 'POST') { options.dataType = 'json'; }
        return ApiClient.ajax(options);
    }

    // Text and attribute values: innerHTML escapes & < >, the quotes are escaped here (a link
    // inside href="..." must never close the attribute).
    function esc(text) {
        var div = document.createElement('div');
        div.textContent = text == null ? '' : String(text);
        return div.innerHTML.replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    function when(iso) {
        var d = iso ? new Date(iso) : null;
        return d && !isNaN(d.getTime()) ? d.toLocaleString() : '';
    }

    function day(iso) {
        var d = iso ? new Date(iso) : null;
        return d && !isNaN(d.getTime()) ? d.toLocaleDateString() : '';
    }

    // Two-way sync for one user. The plugin decides the words (shared with the Jellyfin page).
    // Users with a two-way request in flight: their Apply, Cancel and Undo stay disabled, even when
    // the page redraws before the answer (the plugin refuses a second Apply or Undo with 409 anyway).
    var inFlight = {};

    function twoWay(status, user) {
        var t = user.twoWay;
        var dis = inFlight[user.id] ? ' disabled' : '';
        if (!t || !t.visible) { return ''; }
        var html = '<div class="bbTwoWay" style="margin-top:.8em;padding-top:.6em;border-top:1px solid rgba(128,128,128,.3);">'
            + '<div class="listItemBodyText"><strong>Two-way sync</strong></div>';
        if (t.switchShown) {
            html += '<label style="display:flex;align-items:center;gap:.5em;margin:.4em 0;cursor:pointer;">'
                + '<input type="checkbox" class="bbTwoWaySwitch"' + (t.enabled ? ' checked' : '') + ' style="width:1.2em;height:1.2em;" />'
                + '<span>' + esc(status.twoWaySwitchLabel) + '</span></label>'
                + '<div class="fieldDescription">' + esc(status.twoWaySwitchHelp) + '</div>';
        }
        if (t.stateText) {
            html += '<div class="listItemBodyText secondary bbTwoWayState" style="margin-top:.4em;">' + esc(t.stateText)
                + (t.stateUrl ? ' <a href="' + esc(t.stateUrl) + '" target="_blank" rel="noopener" style="color:inherit;text-decoration:underline;">' + esc(t.stateUrlText) + '</a>' : '') + '</div>';
        }
        if (t.statusText) {
            html += '<div class="listItemBodyText secondary bbTwoWayStatus" style="margin-top:.4em;">' + esc(t.statusText) + '</div>';
        }
        if (t.sample && t.sample.length) {
            html += '<div class="listItemBodyText secondary bbTwoWaySample">For example: ' + t.sample.map(esc).join(', ') + '.</div>';
        }
        if (t.canApply || t.canCancel) {
            html += '<div style="margin-top:.4em;display:flex;gap:.5em;">'
                + (t.canApply ? '<button is="emby-button" type="button" class="raised button-submit bbTwoWayApply"' + dis + '><span>Apply</span></button>' : '')
                + (t.canCancel ? '<button is="emby-button" type="button" class="raised bbTwoWayCancel"' + dis + '><span>Cancel</span></button>' : '')
                + '</div>';
        }
        if (t.lastSyncAt) {
            html += '<div class="listItemBodyText secondary bbTwoWayLast">Last sync ' + esc(when(t.lastSyncAt)) + ': ' + esc(t.lastSyncText) + '</div>';
        }
        if (t.problem) {
            html += '<div class="listItemBodyText secondary bbTwoWayProblem">' + esc(t.problem) + '</div>';
        }
        if (t.undoText) {
            html += '<div class="listItemBodyText secondary bbTwoWayUndoText" style="margin-top:.4em;">' + esc(t.undoText)
                + (t.undoUntil ? ' Available until ' + esc(day(t.undoUntil)) + '.' : '') + '</div>';
        }
        if (t.canUndo) {
            html += '<button is="emby-button" type="button" class="raised bbTwoWayUndo"' + dis + '><span>Undo the first sync</span></button>';
        }
        if (t.undoResult) {
            html += '<div class="listItemBodyText secondary bbTwoWayUndoResult">' + esc(t.undoResult) + '</div>';
        }
        return html + '</div>';
    }

    // The plugin decides the words (shared with the Jellyfin page); the page only shows them.
    function busy(status) {
        return status.users.some(function (user) { return user.importRunning || user.pairing === 'WaitingForApproval' || (user.twoWay && user.twoWay.busy); });
    }

    function render(view, status) {
        var notice = view.querySelector('.bbNotice');
        if (status.updateRequired) {
            notice.textContent = 'Update the Bingebase plugin: Bingebase no longer accepts this version. Nothing is sent until then; plays waiting are kept.';
            notice.style.display = 'block';
        } else {
            notice.style.display = 'none';
        }

        var html = '';
        status.users.forEach(function (user) {
            html += '<div class="listItem listItem-border" data-user="' + esc(user.id) + '" style="display:flex;align-items:center;gap:1em;padding:.8em 0;">'
                + '<div class="listItemBody" style="flex-grow:1;"><h3 class="listItemBodyText">' + esc(user.name) + '</h3>'
                + '<div class="listItemBodyText secondary bbState">' + esc(user.summary || (user.linked ? 'Linked.' : 'Not linked.')) + '</div>';
            if (user.userCode) {
                var url = user.verificationUrl + '?code=' + encodeURIComponent(user.userCode);
                html += '<div class="listItemBodyText secondary bbCode">Code <strong style="font-size:1.4em;letter-spacing:.15em;">' + esc(user.userCode) + '</strong>'
                    + ': go to <a href="' + esc(url) + '" class="button-link" style="color:inherit;text-decoration:underline;" target="_blank" rel="noopener">' + esc(user.verificationUrl) + '</a> signed in to your Bingebase account and allow it.</div>';
            }
            html += twoWay(status, user) + '</div>';
            if (user.linked) {
                html += '<button is="emby-button" type="button" class="raised bbImport"><span>Send plays now</span></button>'
                    + '<button is="emby-button" type="button" class="raised bbUnlink"><span>Unlink</span></button>';
            } else {
                html += '<button is="emby-button" type="button" class="raised button-submit bbLink"><span>' + (user.userCode ? 'New code' : 'Link') + '</span></button>';
            }
            html += '</div>';
        });
        view.querySelector('.bbUsers').innerHTML = html;
    }

    function View(view, params) {
        BaseView.apply(this, arguments);
        var self = this;
        self.timer = null;

        // While an import runs or a code waits, ask again every 5 seconds; stop once all is settled.
        self.refresh = function () {
            clearTimeout(self.timer);
            return api('GET', 'Status').then(function (status) {
                render(view, status);
                if (busy(status) && !self.paused) {
                    self.timer = setTimeout(self.refresh, 5000);
                }
            });
        };

        view.querySelector('.bbUsers').addEventListener('change', function (e) {
            var row = e.target.closest('[data-user]');
            if (!row || !e.target.classList.contains('bbTwoWaySwitch')) { return; }
            e.target.disabled = true;
            var path = 'Users/' + row.getAttribute('data-user') + '/TwoWay/' + (e.target.checked ? 'On' : 'Off');
            api('POST', path).then(self.refresh, self.refresh);
        });

        view.querySelector('.bbUsers').addEventListener('click', function (e) {
            var button = e.target.closest('button');
            var row = e.target.closest('[data-user]');
            if (!button || !row) { return; }
            var userId = row.getAttribute('data-user');
            if (button.classList.contains('bbTwoWayUndo') && !button.getAttribute('data-sure')) {
                // Asks once more in place: Undo marks items unplayed again.
                button.setAttribute('data-sure', '1');
                button.querySelector('span').textContent = 'Press again to undo';
                setTimeout(function () { if (button.isConnected) { button.removeAttribute('data-sure'); button.querySelector('span').textContent = 'Undo the first sync'; } }, 6000);
                return;
            }
            var twoWayAction = button.classList.contains('bbTwoWayApply') || button.classList.contains('bbTwoWayCancel') || button.classList.contains('bbTwoWayUndo');
            if (twoWayAction && inFlight[userId]) { return; }
            button.disabled = true;
            if (twoWayAction) { inFlight[userId] = true; }
            var action = button.classList.contains('bbTwoWayApply') ? api('POST', 'Users/' + userId + '/TwoWay/Apply')
                : button.classList.contains('bbTwoWayCancel') ? api('POST', 'Users/' + userId + '/TwoWay/Cancel')
                : button.classList.contains('bbTwoWayUndo') ? api('POST', 'Users/' + userId + '/TwoWay/Undo')
                : button.classList.contains('bbLink') ? api('POST', 'Users/' + userId + '/Link')
                : button.classList.contains('bbUnlink') ? api('DELETE', 'Users/' + userId + '/Link')
                : button.classList.contains('bbImport') ? api('POST', 'Users/' + userId + '/Import')
                : null;
            if (action) {
                var done = function () { delete inFlight[userId]; return self.refresh(); };
                action.then(done, done);
            }
        });

        view.querySelector('.bbForm').addEventListener('submit', function (e) {
            e.preventDefault();
            loading.show();
            ApiClient.getPluginConfiguration(pluginId).then(function (config) {
                config.PauseSync = view.querySelector('.bbPauseSync').checked;
                config.ServerUrl = view.querySelector('.bbServerUrl').value.trim();
                return ApiClient.updatePluginConfiguration(pluginId, config);
            }).then(function (result) {
                if (window.Dashboard && Dashboard.processPluginConfigurationUpdateResult) {
                    Dashboard.processPluginConfigurationUpdateResult(result);
                } else {
                    loading.hide();
                }
                return self.refresh();
            });
            return false;
        });
    }

    Object.assign(View.prototype, BaseView.prototype);

    View.prototype.onResume = function (options) {
        BaseView.prototype.onResume.apply(this, arguments);
        var self = this;
        var view = this.view;
        self.paused = false;
        loading.show();
        ApiClient.getPluginConfiguration(pluginId).then(function (config) {
            view.querySelector('.bbPauseSync').checked = !!config.PauseSync;
            view.querySelector('.bbServerUrl').value = config.ServerUrl || '';
            return self.refresh();
        }).then(function () { loading.hide(); }, function () { loading.hide(); });
    };

    View.prototype.onPause = function () {
        BaseView.prototype.onPause.apply(this, arguments);
        this.paused = true;
        clearTimeout(this.timer);
    };

    return View;
});
