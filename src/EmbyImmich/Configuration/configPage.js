define(['baseView', 'loading', 'emby-input', 'emby-button', 'emby-checkbox', 'emby-scroller'], function (BaseView, loading) {
    'use strict';
    function requestJson(options) {
        if (options.type === 'GET' && typeof ApiClient.getJSON === 'function') return ApiClient.getJSON(options.url);
        options.method = options.type;
        options.body = options.data;
        options.headers = { 'X-Emby-Token': ApiClient.accessToken() };
        if (options.contentType) options.headers['Content-Type'] = options.contentType;
        return ApiClient.ajax(options).then(function (response) {
            if (response && typeof response.json === 'function') {
                if (!response.ok) throw response;
                return response.json();
            }
            return response;
        });
    }
    function errorMessage(error, fallback, key) {
        var status = error && (error.status || error.statusCode);
        var body = error && typeof error.clone === 'function' ? error.clone().text() :
            Promise.resolve(error && (error.responseText || error.Message || error.message) || '');
        return body.then(function (text) {
            if (typeof text !== 'string') text = '';
            try {
                var parsed = JSON.parse(text);
                text = parsed.ResponseStatus && parsed.ResponseStatus.Message || parsed.Message || '';
            } catch (ignored) {
                var report = text.match(/System\.[\w.]+Exception:\s*(?:System\.[\w.]+Exception:\s*)?([^\r\n]+)/);
                if (report) text = report[1];
                else if (/<(?:html|!doctype)/i.test(text)) text = '';
            }
            [key, ApiClient.accessToken()].filter(Boolean).forEach(function (secret) { text = text.split(secret).join('[redacted]'); });
            text = text.replace(/https?:\/\/\S+/gi, '[server URL]').replace(/[\r\n\t]+/g, ' ').trim().slice(0, 700);
            return fallback + (status ? ' (HTTP ' + status + ')' : '') + (text ? ': ' + text : '. Check the Emby log.');
        }, function () { return fallback + '. Could not read the server error; check the Emby log.'; });
    }
    function failureDiagnostics(status, channel, version) {
        // Export allowlisted data, not redacted raw logs or arbitrary error/stage text.
        var stages = ['Preparing', 'Reading Immich album inventory', 'Reading complete album inventory',
            'Checking/downloading original', 'Checking video for conversion', 'Export album verified',
            'Export libraries verified', 'Creating or checking export library', 'Scanning export library',
            'Verifying export album and media index', 'Rechecking approved removals', 'Removing approved managed photos',
            'Export complete; scan the Emby library', 'Refreshing Direct album', 'Scanning Direct catalog',
            'Verifying Direct catalog index', 'Direct album verified', 'Direct catalog refreshed', 'Verifying Direct media',
            'Conversion approved', 'Skipping videos that need conversion', 'Recovering converted video index',
            'Converting approved video', 'Scanning converted video', 'Complete'];
        var stage = stages.indexOf(status.Stage) !== -1 ? status.Stage : 'Stage details omitted for privacy';
        var error = 'Refresh failed; detailed error omitted for privacy. Review the error locally.';
        var text = typeof status.Error === 'string' ? status.Error : '';
        var http = text.match(/\bHTTP ([45]\d{2})\b/i);
        if (http) error = 'Request failed (HTTP ' + http[1] + '). Check permissions and connectivity.';
        else if (/^Export filesystem error:/.test(text))
            error = 'Filesystem operation failed. Check permissions and free space.';
        else if (/^Could not save refresh status:/.test(text))
            error = 'Could not persist refresh status. Review Emby storage locally.';
        else if (/^Immich connection\/download failed:/.test(text))
            error = 'Immich connection/download failed. Check read permissions and connectivity.';
        function count(value) { return typeof value === 'number' && isFinite(value) ? Math.max(0, Math.min(1000000000, Math.floor(value))) : 0; }
        function time(value) {
            if (typeof value !== 'string' || !/^\d{4}-\d{2}-\d{2}T/.test(value)) return null;
            var date = new Date(value);
            return isNaN(date.getTime()) ? null : date.toISOString();
        }
        return {
            SchemaVersion:1, PluginVersion:/^\d{1,6}(?:\.\d{1,6}){2,3}$/.test(version) ? version : 'unknown',
            Channel:channel, State:'Failed', Stage:stage, StageDetailsOmitted:stage !== status.Stage,
            Error:error, Origin:['Manual', 'Scheduled', 'Automatic'].indexOf(status.Origin) !== -1 ? status.Origin : 'Unknown',
            CombinedRefresh:status.IsCombined === true, StartedAt:time(status.StartedAt), FinishedAt:time(status.FinishedAt),
            Counts:{ Completed:count(status.Completed), Total:count(status.Total), Added:count(status.Added),
                Updated:count(status.Updated), Unchanged:count(status.Unchanged), Conflicts:count(status.Conflicts),
                Removed:count(status.Removed), CompletedAlbums:count(status.CompletedAlbums),
                PendingConversions:count(status.PendingConversions), QueuedConversions:count(status.QueuedConversions) }
        };
    }
    function View(view, params) {
        BaseView.apply(this, arguments);
        var instance = this;
        function node(selector) { return view.querySelector(selector); }
        var saved = null, setup = null, job = null, knownAlbums = {};
        var visible = false, epoch = 0, jobTimer = null, statusKnown = false;
        var busy = false, setupGeneration = 0, lastJobKey = null, initialized = false;
        var baseError = '', albumError = '', errorField = '', redactionKey = '';
        var pollGeneration = 0, lastParameterFailure = null;
        var settingsLocked = true, lockKnown = false, lockPending = false, lockError = false, lockGeneration = 0;
        var imageRiskAcknowledged = false;
        var resetLibrariesOnly = false;
        var deletingAlbum = null;
        var buildVersion = 'unknown', reportUrl = null, reportOpener = null, reportPack = null, reportDraft = null;
        var reportDefaultTitle = null;
        var reportOpening = false, reportPaused = false, retainedReport = null;
        function closeReport() {
            if (reportUrl) URL.revokeObjectURL(reportUrl);
            reportUrl = null;
            node('.downloadDiagnostics').removeAttribute('href');
            node('.issueDraft').removeAttribute('href');
            node('.issueDraft').hidden = true;
            node('#immichFailureDiagnostics').value = '';
            node('.issuePreview').value = '';
            node('.issueFullPreview').value = '';
            node('.issueDraftTitle').textContent = '';
            node('.issueDraftHelp').textContent = '';
            node('.copyIssue').disabled = true;
            node('.issueReviewed').checked = false;
            node('.issueReviewed').disabled = true;
            node('.openIssue').disabled = true;
            reportPack = null;
            reportDraft = null;
            reportDefaultTitle = null;
            reportOpening = false;
            if (!reportPaused) retainedReport = null;
            if (visible && reportOpener) reportOpener.focus();
            reportOpener = null;
        }
        function reportText(value, limit) {
            var text = String(value || '').trim();
            [redactionKey, node('.apiKey').value, ApiClient.accessToken(), saved && saved.ServerUrl,
                saved && saved.OutputRoot, saved && saved.EmbyPublicUrl].filter(Boolean).forEach(function (secret) {
                text = text.split(secret).join('[redacted]');
            });
            text = text.replace(/https?:\/\/\S+/gi, '[URL omitted]')
                .replace(/\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,})\b/g, '[credential omitted]')
                .replace(/(?:[A-Za-z]:\\|\\\\)[^\s"'<>]+/g, '[path omitted]')
                .replace(/(^|\s)\/(?:home|Users|config|mnt|var|tmp|opt|media)(?:\/[^\s"'<>]*)?/g, '$1[path omitted]')
                .replace(/((?:api[-_ ]?key|token|password)["']?\s*[:=]\s*["']?)[^\s"',;}]+/gi, '$1[credential omitted]')
                .replace(/(\b(?:Bearer|Basic)\s+)[A-Za-z0-9+/_=-]{20,}/gi, '$1[credential omitted]');
            return Array.from(text).slice(0, limit).map(function (character) {
                var code = character.charCodeAt(0);
                return character.length === 1 && code >= 0xd800 && code <= 0xdfff ? '\uFFFD' : character;
            }).join('');
        }
        function issueUrl(title, body) {
            return 'https://github.com/oconnoradv/EmbyImmich/issues/new?title=' +
                encodeURIComponent(title) + '&body=' + encodeURIComponent(body);
        }
        function validIssueDraft(draft) {
            var url = new URL(draft.Url);
            return draft.Url.length <= 2000 && url.protocol === 'https:' && url.hostname === 'github.com' &&
                !url.username && !url.password && !url.port && !url.hash &&
                url.pathname === '/oconnoradv/EmbyImmich/issues/new' &&
                Array.from(url.searchParams.keys()).length === 2 &&
                url.searchParams.get('title') === draft.Title && url.searchParams.get('body') === draft.Body;
        }
        function reportHelp(text) {
            if (node('.issueDraftHelp').textContent !== text) node('.issueDraftHelp').textContent = text;
        }
        function draftMatchesReview() {
            return reportDraft && validIssueDraft(reportDraft) && node('.issueDraft').href === reportDraft.Url &&
                node('.issuePreview').value === reportDraft.Body && node('.issueDraftTitle').textContent === reportDraft.Title;
        }
        function updateReport() {
            if (!reportPack) return;
            var report = {
                Type:node('.issueType').value === 'Enhancement' ? 'Enhancement' : 'Bug',
                Title:reportText(node('.issueTitle').value, 100),
                Description:reportText(node('.issueDescription').value, 3000),
                Steps:reportText(node('.issueSteps').value, 1500),
                Expected:reportText(node('.issueExpected').value, 1500),
                EmbyVersion:reportText(node('.issueEmbyVersion').value, 40) || 'Not provided',
                ImmichVersion:reportText(node('.issueImmichVersion').value, 40) || 'Not provided'
            };
            if (reportPack.State !== 'Failed')
                reportPack.Channel = ['Export', 'Direct'].indexOf(node('.issueChannel').value) !== -1 ?
                    node('.issueChannel').value : 'General';
            if (reportPack.State !== 'Failed' && node('.issueTitle').value === reportDefaultTitle) {
                report.Title = reportText('EmbyImmich ' + reportPack.PluginVersion + ': ' +
                    (Array.from(report.Description).slice(0, 65).join('').replace(/[\r\n]+/g, ' ') ||
                        (report.Type === 'Enhancement' ? 'enhancement request' : 'issue report')), 100);
                node('.issueTitle').value = reportDefaultTitle = report.Title;
            }
            var description = report.Description || (reportPack.State === 'Failed' ?
                'The ' + reportPack.Channel + ' refresh failed.' : '');
            var summary = 'Type: ' + report.Type + '\nPlugin: ' + reportPack.PluginVersion +
                '\nChannel: ' + reportPack.Channel;
            if (reportPack.State === 'Failed')
                summary += '\nState: Failed\nStage: ' + reportPack.Stage + '\nError: ' + reportPack.Error;
            var body = '## Issue summary\n\nType: ' + report.Type + '\nPlugin: ' + reportPack.PluginVersion +
                '\nEmby: ' + report.EmbyVersion + '\nImmich: ' + report.ImmichVersion + '\nChannel: ' + reportPack.Channel;
            if (reportPack.State === 'Failed')
                body += '\nState: Failed\nStage: ' + reportPack.Stage + '\nError: ' + reportPack.Error;
            body += '\n\n## Description\n\n' + description + '\n\n## Reproduction steps\n\n' +
                (report.Steps || 'Not provided') + '\n\n## Expected behavior\n\n' + (report.Expected || 'Not provided') +
                '\n\n## Diagnostics\n\nA reviewed sanitized JSON pack is available in the plugin for optional manual attachment. No raw logs are included.';
            reportPack.Report = report;
            reportPack.ReviewedIssue = body;
            var draft = { Title:report.Title, Body:body, Url:issueUrl(report.Title, body) };
            var compact = draft.Url.length > 2000;
            if (compact) {
                draft.Title = Array.from(report.Title).slice(0, 60).join('');
                [240, 120, 60, 30, 0].some(function (limit) {
                    var excerpt = Array.from(description).slice(0, limit).join('');
                    draft.Body = '## Issue summary\n\n' + summary + '\n\n## Description\n\n' +
                        (excerpt || 'See the full report in the plugin.') +
                        (excerpt.length < description.length ? '\n[Description shortened for the draft URL.]' : '') +
                        '\n\nThis is a compact draft. The full reviewed report and versions remain in the plugin. ' +
                        'Copying or attaching optional diagnostics is not required.';
                    draft.Url = issueUrl(draft.Title, draft.Body);
                    return draft.Url.length <= 2000;
                });
            }
            reportPack.GitHubIssue = { Title:draft.Title, Body:draft.Body, Compact:compact };
            var json = JSON.stringify(reportPack, null, 2);
            var changed = !reportDraft || reportDraft.Url !== draft.Url || node('#immichFailureDiagnostics').value !== json;
            if (changed) {
                reportOpening = false;
                node('.issueReviewed').checked = false;
                node('.issueDraft').hidden = true;
                if (reportUrl) URL.revokeObjectURL(reportUrl);
                reportUrl = URL.createObjectURL(new Blob([json], { type:'application/json' }));
            }
            reportDraft = draft;
            node('#immichFailureDiagnostics').value = json;
            node('.issuePreview').value = draft.Body;
            node('.issueDraftTitle').textContent = draft.Title;
            node('.issueFullPreview').value = body;
            node('.downloadDiagnostics').href = reportUrl;
            node('.downloadDiagnostics').download = 'EmbyImmich-' + reportPack.PluginVersion + '-' +
                reportPack.Channel + (reportPack.State === 'Failed' ? '-failure.json' : '-issue.json');
            var ready = !!(report.Title && description && validIssueDraft(draft));
            node('.issueDescription').required = reportPack.State !== 'Failed';
            node('label[for="immichIssueDescription"]').textContent = reportPack.State === 'Failed' ?
                'Additional observations (optional)' : report.Type === 'Enhancement' ?
                    'Describe the requested enhancement' : 'Describe the problem';
            if (ready) node('.issueDraft').href = draft.Url;
            else node('.issueDraft').removeAttribute('href');
            node('.issueReviewed').disabled = !ready;
            node('.openIssue').disabled = !ready || !node('.issueReviewed').checked;
            if (node('.openIssue').disabled) node('.issueDraft').hidden = true;
            node('.issueDraft').setAttribute('aria-disabled', String(node('.openIssue').disabled));
            node('.copyIssue').disabled = !ready;
            var help = !ready ? 'Enter an issue title and description first.' :
                compact ? 'Review the compact issue below. The full report is preserved in optional diagnostics; no copying or attachment is required.' :
                    'Review the issue below, confirm that you reviewed it, then open GitHub. Diagnostics are optional.';
            reportHelp(help);
        }
        function resetReportReview() {
            node('.issueReviewed').checked = false;
            updateReport();
            reportHelp('The report or destination changed. Review the current issue again before opening GitHub.');
        }
        function restoreReport() {
            if (!retainedReport) return;
            var retained = retainedReport;
            retainedReport = null;
            try {
                reportPack = retained.Pack;
                reportOpener = retained.Opener;
                reportDefaultTitle = retained.DefaultTitle;
                [['.issueType', 'Type'], ['.issueTitle', 'Title'], ['.issueDescription', 'Description'],
                    ['.issueSteps', 'Steps'], ['.issueExpected', 'Expected'],
                    ['.issueEmbyVersion', 'EmbyVersion'], ['.issueImmichVersion', 'ImmichVersion']].forEach(function (field) {
                    node(field[0]).value = reportPack.Report[field[1]];
                });
                node('.issueChannel').value = reportPack.Channel;
                node('.issueChannel').disabled = reportPack.State === 'Failed';
                updateReport();
                if (reportDraft.Url === retained.Url && node('#immichFailureDiagnostics').value === retained.Json) {
                    node('.issueReviewed').checked = true;
                    updateReport();
                    node('.issueDraft').hidden = false;
                    reportOpening = true;
                    reportHelp('Your reviewed issue is retained. Reopen the link if GitHub sign-in lost the draft.');
                }
                node('.failureReportDialog').showModal();
                node('#immichFailureReportTitle').focus();
            } catch (error) {
                closeReport();
                fail(error, 'Could not restore the reviewed issue report');
            }
        }
        function openReport(button, channel, status, type) {
            try {
                closeReport();
                reportPack = status ? failureDiagnostics(status, channel, buildVersion) : {
                    SchemaVersion:1, PluginVersion:/^\d{1,6}(?:\.\d{1,6}){2,3}$/.test(buildVersion) ? buildVersion : 'unknown',
                    Channel:'General', State:'Not applicable'
                };
                node('.issueType').value = type === 'Enhancement' ? 'Enhancement' : 'Bug';
                node('.issueChannel').value = channel || 'General';
                node('.issueChannel').disabled = !!status;
                node('.issueTitle').value = 'EmbyImmich ' + reportPack.PluginVersion + ': ' +
                    (status ? channel + ' failure' : type === 'Enhancement' ? 'enhancement request' : 'issue report');
                reportDefaultTitle = node('.issueTitle').value;
                node('.issueDescription').value = '';
                node('.issueOptions').open = false;
                node('.issueDiagnostics').open = false;
                ['.issueSteps', '.issueExpected', '.issueEmbyVersion', '.issueImmichVersion'].forEach(function (selector) {
                    node(selector).value = '';
                });
                updateReport();
                reportOpener = button;
                node('.failureReportDialog').showModal();
                node('#immichFailureReportTitle').focus();
            } catch (error) {
                closeReport();
                fail(error, 'Could not prepare sanitized issue report');
            }
        }
        function current(value) { return visible && epoch === value; }
        function ids(value) { return (value || '').split(',').map(function (id) { return id.trim(); }).filter(Boolean); }
        function values() {
            return {
                ServerUrl: node('.serverUrl').value.trim(), AllowInsecureHttp: node('.allowHttp').checked,
                OutputRoot: node('.outputRoot').value.trim(), ExportPhotos: node('.exportPhotos').checked,
                ExportVideos: node('.exportVideos').checked, DisableAdminPreview: true,
                NormalizeExportVideos: node('.normalizeExportVideos').checked,
                EnableNativeDirect: !!node('.directAlbumIds').value.trim(), ShowSetupTools: node('.showSetupTools').checked,
                EmbyPublicUrl: node('.embyPublicUrl').value.trim(), AlbumIds: node('.albumIds').value.trim(),
                DirectAlbumIds: node('.directAlbumIds').value.trim(), ExportRefreshInterval: node('.exportRefreshInterval').value,
                DisabledAlbumIds: node('.disabledAlbumIds').value.trim(),
                ExportRefreshTime: ['Weekly', 'Monthly'].indexOf(node('.exportRefreshInterval').value) !== -1 ?
                    node('.exportRefreshTime').value : node('.exportRefreshTime').value || '09:00',
                ExportRefreshDay: Number(node('.exportRefreshDay').value)
            };
        }
        function unsaved() { return !saved || JSON.stringify(values()) !== JSON.stringify(saved) || !!node('.apiKey').value; }
        function running() {
            return job && [job, job.ExportStatus, job.DirectStatus, job.ConversionStatus].some(active);
        }
        function active(item) { return item && (item.State === 'Running' || item.State === 'Cancelling' || item.State === 'AwaitingApproval'); }
        function message(text, level) {
            node('.result').textContent = text;
            node('.result').hidden = !text;
            node('.result').dataset.level = level || 'success';
            node('.result').dataset.error = String(level === 'error');
        }
        function fail(error, fallback, scope, field) {
            var value = epoch;
            return errorMessage(error, fallback, redactionKey || node('.apiKey').value).then(function (text) {
                if (!current(value)) return;
                if (scope === 'base') { baseError = text; errorField = field || ''; node('.baseSetup').open = true; }
                if (scope === 'albums') { albumError = text; node('.albumsSection').open = true; }
                message(text, 'error');
                update();
            });
        }
        function formatTime(value) {
            if (!value) return 'Never';
            var date = new Date(value);
            return isNaN(date.getTime()) ? 'Unavailable' : date.toLocaleString(undefined, { timeZoneName: 'short' });
        }
        function level(item, selected) {
            if (!selected) return 'neutral';
            if (!item || item.State === 'Idle') return 'warning';
            if (item.State === 'Failed' || item.Error && item.State !== 'Interrupted') return 'error';
            if (item.State === 'Partial' && item.SkippedConversionsByAdmin === true && !item.Conflicts) return 'success';
            if (item.State === 'Interrupted' || item.State === 'Warning' || item.State === 'Partial' ||
                item.State === 'AwaitingApproval' || item.Conflicts) return 'warning';
            return active(item) ? 'running' : item.State === 'Completed' ? 'success' : 'warning';
        }
        function modeText(item, selected) {
            if (!selected) return 'Not selected';
            if (!item) return 'Not refreshed';
            return item.State === 'Completed' && item.Conflicts ? 'Warning' : item.State;
        }
        function renderModes() {
            if (!job || !saved) return;
            var levels = [], lines = [];
            [['Export', '.exportSummary', job.ExportStatus, ids(saved.AlbumIds).length],
                ['Direct', '.directSummary', job.DirectStatus, ids(saved.DirectAlbumIds).length]].forEach(function (mode) {
                var item = mode[2], selected = !!mode[3], state = modeText(item, selected);
                var color = level(item, selected);
                var pending = job.IsCombined && job.PendingOperation === mode[0];
                if (pending) {
                    state = active(job) ? 'Queued for Refresh Both' : 'Not started; Refresh Both stopped';
                    color = 'warning';
                }
                if (!pending && mode[0] === 'Direct' && selected && item && item.State === 'Completed' && !item.MediaVerification) {
                    color = 'warning'; state += ' (media verification required)';
                }
                var scheduleFailed = mode[0] === 'Export' && saved.ExportRefreshInterval !== 'Disabled' &&
                    /^Scheduled Export could not start:/.test(job.ExportScheduleMessage || '');
                if (scheduleFailed) { color = 'error'; state += ' (scheduled start failed)'; }
                levels.push(color);
                var time = item && (item.FinishedAt || item.StartedAt);
                node(mode[1]).dataset.level = color;
                var modeDetails = [state, 'Last refresh: ' + formatTime(time),
                    item && item.Origin ? 'Started by: ' + item.Origin : '',
                    active(item) ? 'In progress since ' + formatTime(item.StartedAt) : '',
                    item && item.Conflicts ? item.Conflicts + ' conflicts retained.' : '',
                    item && item.PendingConversions ? item.PendingConversions + (item.SkippedConversionsByAdmin ?
                        ' videos skipped at administrator request; review remains available.' : ' videos need conversion review.') : '', item && item.Error || '',
                    item && item.MediaVerification || '',
                    scheduleFailed ? job.ExportScheduleMessage : ''].filter(Boolean).join('\n');
                if (node(mode[1] + ' span').textContent !== modeDetails) node(mode[1] + ' span').textContent = modeDetails;
                lines.push(mode[0] + ': ' + state + (time ? ' - ' + formatTime(time) : ''));
            });
            node('.refreshSummary').textContent = lines.join('\n');
            var conversion = job.ConversionStatus;
            var conversionLevel = conversion && conversion.State !== 'Idle' ? level(conversion, true) : 'neutral';
            node('.conversionSummary').dataset.level = conversionLevel;
            var conversionText = conversion && conversion.State !== 'Idle' ?
                [conversion.State, conversion.Stage, conversion.Asset, conversion.Total ?
                    conversion.Completed + ' / ' + conversion.Total + ' videos processed' : '', conversion.Error || ''].filter(Boolean).join('\n') :
                job.ExportStatus && job.ExportStatus.QueuedConversions ?
                    job.ExportStatus.QueuedConversions + ' approved videos queued.' : 'No conversion activity.';
            if (node('.conversionSummary span').textContent !== conversionText) node('.conversionSummary span').textContent = conversionText;
            view.querySelectorAll('.reportFailure').forEach(function (button) {
                var item = job[button.dataset.operation + 'Status'];
                button.hidden = !item || item.State !== 'Failed' || job.IsCombined && item.Id !== job.Id;
                button.disabled = !statusKnown || !!busy;
            });
            if (conversionLevel === 'error' || conversionLevel === 'warning' || conversionLevel === 'running') levels.push(conversionLevel);
            var overall = ['error', 'warning', 'running', 'success'].find(function (value) { return levels.indexOf(value) !== -1; }) || 'neutral';
            node('.refreshSection').dataset.level = overall;
            var ownLevel = job.Operation ? level(job, true) : 'neutral';
            if (job.Operation === 'Direct' && job.State === 'Completed' && !job.MediaVerification) ownLevel = 'warning';
            node('.refreshStatus').dataset.level = ownLevel;
            node('.refreshStatus').dataset.error = String(ownLevel === 'error');
            var key = JSON.stringify([lines, overall]);
            if (key !== lastJobKey) {
                node('.refreshSection').open = overall !== 'success';
                lastJobKey = key;
            }
            var scheduleText = setup && setup.LibrariesResetPending ?
                'Scheduled Export is paused until all selected libraries pass a manual refresh. Settings are preserved.' :
                setup && setup.ExportRefreshCancelled ? 'Scheduled Export is paused after cancellation. Resume Export manually; schedule settings are preserved.' :
                saved.ExportRefreshInterval === 'Disabled' ? 'Automatic Export refresh is disabled.' :
                'Next Export refresh: ' + formatTime(job.ExportScheduleNextAt) + '. ' + (job.ExportScheduleMessage || '');
            if (node('.scheduleStatus').textContent !== scheduleText) node('.scheduleStatus').textContent = scheduleText;
        }
        function step(selector, text, complete, action) {
            var target = node(selector);
            var label = (complete ? 'Complete: ' : 'Remaining: ') + text;
            if (target.dataset.label !== label) {
                target.textContent = label;
                target.dataset.label = label;
                if (!complete && action) {
                    var button = document.createElement('button');
                    button.type = 'button'; button.className = 'raised button-submit'; button.textContent = action.label;
                    button.addEventListener('click', action.run);
                    target.appendChild(button);
                }
            }
            target.dataset.level = complete ? 'success' : 'warning';
            var button = target.querySelector('button');
            if (button) {
                button.disabled = !!busy || !statusKnown || !!running() || unsaved();
            }
        }
        function update() {
            var blocked = busy || !statusKnown || running();
            var editBlocked = blocked || !lockKnown || settingsLocked || lockPending;
            ['.baseFields', '.advancedFields', '.albumFields', '.scheduleFields'].forEach(function (selector) {
                node(selector).disabled = !!editBlocked;
            });
            node('.albumFields').hidden = !imageRiskAcknowledged;
            node('.albumFields').disabled = !!editBlocked || !imageRiskAcknowledged;
            node('.chooseAlbumsLocked').hidden = imageRiskAcknowledged;
            node('.settingsUnlock').checked = lockKnown && !settingsLocked;
            node('.settingsUnlock').disabled = !!blocked || !lockKnown || lockPending;
            var lockText = lockError ? 'Cannot read settings lock. Retrying; settings remain protected.' :
                !lockKnown ? 'Checking settings lock...' : settingsLocked ? 'Locked' : 'Unlocked';
            if (node('.lockStatus').textContent !== lockText) node('.lockStatus').textContent = lockText;
            ['.saveSettings', '.saveAlbums', '.saveSchedule', '.resetSettings', '.resetLibraries',
                '.testConnection', '.testPermissions', '.browseAlbums', '.resetVerification', '.dropResetContents'].forEach(function (selector) {
                node(selector).disabled = !!editBlocked;
            });
            node('.saveAlbums').disabled = !!editBlocked || !imageRiskAcknowledged;
            ['.exportAlbums', '.refreshDirect'].forEach(function (selector) {
                node(selector).disabled = !!blocked || !imageRiskAcknowledged;
            });
            var exportRootMissing = !hasExportRoot();
            node('.exportAlbums').hidden = exportRootMissing;
            node('.exportAlbums').disabled = !!blocked || !imageRiskAcknowledged || exportRootMissing;
            node('.refreshBoth').hidden = exportRootMissing;
            node('.exportSetupNotice').hidden = !exportRootMissing;
            node('.refreshBoth').disabled = !!blocked || !imageRiskAcknowledged || unsaved() || !bothEligible();
            node('.imageRiskSummary').textContent = imageRiskAcknowledged ?
                'Emby cached-image exposure (acknowledged)' : 'Important: Emby cached-image exposure';
            node('.confirmImageRisk').disabled = !!blocked || imageRiskAcknowledged;
            node('.acknowledgeImageRisk').disabled = !!blocked || imageRiskAcknowledged || !node('.confirmImageRisk').checked;
            node('.imageRiskStatus').textContent = imageRiskAcknowledged ?
                'Acknowledged. This does not secure Emby image endpoints.' :
                'An administrator must acknowledge this exposure before selecting albums or starting manual or scheduled refresh.';
            node('.confirmReset').disabled = !!editBlocked || !node('.resetVerification').checked;
            node('.cancelRefresh').hidden = !active(job);
            node('.cancelRefresh').disabled = !!busy || !statusKnown || !job || (job.State !== 'Running' && job.State !== 'AwaitingApproval');
            node('.cancelRefresh').textContent = job && job.State === 'Cancelling' ? 'Cancelling...' : 'Cancel refresh';
            var conversion = job && job.ConversionStatus;
            node('.cancelConversions').hidden = !active(conversion);
            node('.cancelConversions').disabled = !!busy || !statusKnown || !conversion || conversion.State !== 'Running';
            node('.cancelConversions').textContent = conversion && conversion.State === 'Cancelling' ? 'Cancelling conversion...' : 'Cancel conversion';
            node('.resumeConversions').hidden = !(conversion && ['Failed', 'Cancelled', 'Interrupted'].indexOf(conversion.State) !== -1 ||
                job && job.ConversionPaused);
            node('.resumeConversions').disabled = !!blocked;
            node('.reviewConversions').hidden = !(job && (job.State === 'AwaitingApproval' ||
                job.ExportStatus && job.ExportStatus.State === 'Partial' && job.ExportStatus.PendingConversions));
            node('.reviewConversions').disabled = !!busy || !statusKnown ||
                (running() && (!job || job.State !== 'AwaitingApproval'));
            node('.exportAlbums').textContent = job && job.ExportStatus && job.ExportStatus.CanResume ? 'Resume Export Channel' : 'Refresh Export Channel';
            node('.refreshDirect').textContent = job && job.DirectStatus && job.DirectStatus.CanResume ? 'Resume Direct Channel' : 'Refresh Direct Channel';
            var changed = !!saved && unsaved();
            node('.unsavedNotice').hidden = !changed;
            node('.setupTools').hidden = !node('.showSetupTools').checked;
            var calendar = ['Weekly', 'Monthly'].indexOf(node('.exportRefreshInterval').value) !== -1;
            node('.scheduleCalendar').hidden = !calendar;
            node('.exportRefreshDay').disabled = !calendar;
            node('.exportRefreshTime').disabled = !calendar;
            node('.exportRefreshDay').required = calendar;
            node('.exportRefreshTime').required = calendar;
            node('.exportRefreshDay').min = node('.exportRefreshInterval').value === 'Weekly' ? '0' : '1';
            node('.exportRefreshDay').max = node('.exportRefreshInterval').value === 'Weekly' ? '6' : '31';
            var selected = saved && (ids(saved.AlbumIds).length || ids(saved.DirectAlbumIds).length);
            var albumChanged = !saved || values().AlbumIds !== saved.AlbumIds || values().DirectAlbumIds !== saved.DirectAlbumIds ||
                values().DisabledAlbumIds !== saved.DisabledAlbumIds;
            node('.albumsSection').dataset.level = albumError ? 'error' : selected && !albumChanged ? 'success' : 'warning';
            node('.albumsSummary').textContent = albumError || (albumChanged ? 'Selections need saving.' : selected ? 'Album selections saved.' : 'Select albums and save.');
            var selectionText = ids(node('.albumIds').value).length + ' Export / ' + ids(node('.directAlbumIds').value).length + ' Direct selected.';
            if (node('.selectionSummary').textContent !== selectionText) node('.selectionSummary').textContent = selectionText;
            var parametersReady = setup && setup.ConnectionVerified;
            var baseChanged = !!saved && (['ServerUrl', 'AllowInsecureHttp', 'OutputRoot', 'ExportPhotos', 'ExportVideos', 'NormalizeExportVideos', 'EmbyPublicUrl']
                .some(function (key) { return values()[key] !== saved[key]; }) || !!node('.apiKey').value);
            node('.baseSetup').dataset.level = baseError ? 'error' : parametersReady && !baseChanged ? 'success' : 'warning';
            node('.baseSetup').dataset.complete = String(!!(parametersReady && !baseChanged && !baseError));
            node('.baseSummary').textContent = baseError || (baseChanged ? 'Unsaved setup parameters.' : parametersReady ? 'Setup parameters verified.' : 'Setup checks required.');
            ['.serverUrl', '.apiKey', '.outputRoot', '.embyPublicUrl'].forEach(function (selector) {
                node(selector).setAttribute('aria-invalid', String(!!baseError && selector === errorField));
            });
            node('.checklistHint').textContent = setup && setup.Complete && !changed ? 'Setup complete.' : 'Save changes to run connection and permission checks. Refresh each selected channel to finish.';
            step('.checkSaved', 'Settings saved', !!saved && !changed);
            step('.checkConnection', 'Immich connection', !!(setup && setup.ConnectionVerified), { label:'Retry connection', run:checkConnection });
            step('.checkAlbums', 'Albums selected and saved', !!selected && !albumChanged, { label:'Choose albums', run:function () {
                node('.albumsSection').open = true;
                (editBlocked ? node('.settingsUnlock') : node('.browseAlbums')).focus();
            } });
            step('.checkPermissions', 'Selected album permissions', !!(setup && setup.PermissionsVerified), { label:'Retry permission check', run:checkPermissions });
            node('.checkExport').hidden = !saved || !ids(saved.AlbumIds).length;
            node('.checkDirect').hidden = !saved || !ids(saved.DirectAlbumIds).length;
            step('.checkExport', 'Export library and index', !!(setup && setup.ExportLibraryReady), { label:'Refresh Export Channel', run:function () { node('.refreshSection').open = true; node('.exportAlbums').click(); } });
            step('.checkDirect', 'Direct catalog and index', !!(setup && setup.DirectCatalogReady), { label:'Refresh Direct Channel', run:function () { node('.refreshSection').open = true; node('.refreshDirect').click(); } });
            var complete = !!(setup && setup.Complete && !changed && !baseError && !albumError);
            node('.immichChecklist').hidden = complete;
            node('.immichWorkspace').classList.toggle('setupComplete', complete);
            [['.exportLibraryLink', setup && setup.ExportLibraryId], ['.directLibraryLink', setup && setup.DirectLibraryId]]
                .forEach(function (link) {
                    node(link[0]).hidden = !link[1];
                    if (link[1]) {
                        var serverId = ApiClient.serverId();
                        node(link[0]).href = '#!/list/list.html?parentId=' + encodeURIComponent(link[1]) +
                            '&serverId=' + encodeURIComponent(serverId) + '&context=folders';
                    }
                });
            view.querySelectorAll('.deleteAlbum').forEach(function (button) {
                button.disabled = editBlocked || changed;
            });
            view.querySelectorAll('.disableAlbum').forEach(function (button) {
                button.disabled = button.dataset.inactive === 'true' || editBlocked;
            });
            renderModes();
        }
        function hasExportRoot() {
            return !!(saved && (saved.OutputRoot || '').trim());
        }
        function bothEligible() {
            if (!saved || !setup || !setup.ConnectionVerified || !setup.PermissionsVerified ||
                !hasExportRoot() || (!saved.ExportPhotos && !saved.ExportVideos)) return false;
            var disabled = ids(saved.DisabledAlbumIds).map(function (id) { return id.toLowerCase(); });
            return [saved.AlbumIds, saved.DirectAlbumIds].every(function (selection) {
                return ids(selection).some(function (id) { return disabled.indexOf(id.toLowerCase()) === -1; });
            });
        }
        function readLock(value) {
            if (lockPending) return Promise.resolve();
            var generation = ++lockGeneration;
            return requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/SettingsLock') }).then(function (response) {
                if (!current(value) || generation !== lockGeneration) return;
                if (!response || typeof response.Locked !== 'boolean') throw new Error('Invalid settings lock status.');
                settingsLocked = response.Locked; lockKnown = true; lockError = false; update();
            }).catch(function () {
                if (!current(value) || generation !== lockGeneration) return;
                lockKnown = false; lockError = true; update();
            });
        }
        function loadSetup(value) {
            var generation = ++setupGeneration;
            return requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/Setup') }).then(function (response) {
                if (!current(value) || generation !== setupGeneration) return;
                setup = response;
                var legacyNames = Array.isArray(response.LegacyLibraryNames) ? response.LegacyLibraryNames : [];
                node('.legacyLibraries').hidden = legacyNames.length === 0;
                node('.legacyLibraryNames').textContent = legacyNames.join(', ');
                node('.setupState').textContent = response.Message || (response.Complete ? 'Setup verified.' : 'Setup is not complete.');
                if (!initialized && saved) {
                    node('.baseSetup').open = !response.ConnectionVerified || !!baseError;
                    node('.albumsSection').open = !imageRiskAcknowledged ||
                        !(ids(saved.AlbumIds).length || ids(saved.DirectAlbumIds).length) || !!albumError;
                    initialized = true;
                } else if (response.ConnectionVerified && !baseError && !unsaved()) node('.baseSetup').open = false;
                update();
            }).catch(function (error) {
                if (current(value)) return fail(error, 'Could not verify setup status', 'base');
            });
        }
        function poll(value) {
            clearTimeout(jobTimer);
            var generation = ++pollGeneration;
            readLock(value);
            return requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/Refresh/Status') }).then(function (status) {
                if (!current(value) || generation !== pollGeneration) return;
                if (['Idle', 'Running', 'AwaitingApproval', 'Cancelling', 'Cancelled', 'Completed', 'Failed', 'Interrupted', 'Warning', 'Partial'].indexOf(status.State) === -1)
                    throw new Error('The server returned an invalid refresh status.');
                var wasRunning = running();
                var newResult = status.Id && !active(status) && status.State !== 'Idle' &&
                    (!job || job.Id !== status.Id || job.State !== status.State || job.FinishedAt !== status.FinishedAt);
                job = status; statusKnown = true;
                var heading = status.State === 'Idle' ? 'No active refresh.' :
                    (status.IsCombined ? 'Refresh Both - ' : '') + status.Operation + ' refresh: ' + status.State;
                if (status.IsCombined && !active(status)) {
                    heading = 'Refresh Both: ' + ['Export', 'Direct'].map(function (mode) {
                        var item = status[mode + 'Status'];
                        return mode + ' ' + (status.PendingOperation === mode || !item || item.Id !== status.Id ?
                            'not started' : item.State + (item.Conflicts ? ' (conflicts retained)' : ''));
                    }).join('; ');
                }
                var details = [status.Stage, status.Album, status.Asset,
                    status.PendingOperation ? active(status) ? status.PendingOperation + ' will run next.' :
                        status.PendingOperation + ' was not started.' : '',
                    status.Total ? status.Completed + ' / ' + status.Total + ' items processed' : '',
                    status.CompletedAlbums ? status.CompletedAlbums + ' completed albums retained' : '',
                    status.Operation !== 'Direct' && status.Id ? status.Added + ' added, ' + status.Updated + ' updated, ' +
                        status.Unchanged + ' unchanged, ' + status.Conflicts + ' conflicts retained, ' + status.Removed + ' removed.' : '',
                    status.MediaVerification || '', status.Error || ''].filter(Boolean).join('\n');
                if (node('.jobHeading').textContent !== heading) node('.jobHeading').textContent = heading;
                if (node('.jobDetails').textContent !== details) node('.jobDetails').textContent = details;
                var conversionDialog = node('.conversionDialog');
                if (status.State === 'AwaitingApproval' && status.ConversionReviewId && !conversionDialog.open &&
                    !view.querySelector('dialog[open]')) conversionDialog.showModal();
                if (status.State !== 'AwaitingApproval' && conversionDialog.open) conversionDialog.close();
                node('.jobProgress').hidden = !active(status);
                node('.jobProgress').max = status.Total || 1;
                if (status.Total) node('.jobProgress').value = status.Completed;
                else node('.jobProgress').removeAttribute('value');
                if (status.Id !== lastParameterFailure && status.Error && status.SetupField) {
                    lastParameterFailure = status.Id;
                    baseError = status.Error;
                    errorField = { ServerUrl:'.serverUrl', ApiKey:'.apiKey', OutputRoot:'.outputRoot',
                        EmbyPublicUrl:'.embyPublicUrl' }[status.SetupField] || '';
                    node('.baseSetup').open = true;
                }
                update();
                if (newResult || wasRunning && !running()) return loadSetup(value);
            }).catch(function (error) {
                if (!current(value) || generation !== pollGeneration) return;
                statusKnown = false; update();
                return errorMessage(error, 'Cannot read refresh status; server work may still be running', redactionKey).then(function (text) {
                    if (!current(value) || generation !== pollGeneration) return;
                    node('.jobDetails').textContent = text + '\nRetrying status automatically; no refresh will be restarted.';
                    node('.refreshStatus').dataset.error = 'true';
                    node('.refreshStatus').dataset.level = 'error';
                    node('.refreshSection').dataset.level = 'error'; node('.refreshSection').open = true;
                });
            }).then(function () { if (current(value) && generation === pollGeneration) jobTimer = setTimeout(function () { poll(value); }, 2000); });
        }
        function applyFilter() {
            var filter = node('.albumSearch').value.trim().toLowerCase();
            view.querySelectorAll('.albumRow').forEach(function (row) { row.hidden = row.dataset.name.indexOf(filter) === -1; });
        }
        function renderSelections() {
            node('.selectedAlbums').textContent = '';
            var exports = ids(node('.albumIds').value), direct = ids(node('.directAlbumIds').value);
            var disabled = ids(node('.disabledAlbumIds').value);
            var union = Array.from(new Set(exports.concat(direct, disabled).map(function (id) { return id.toLowerCase(); })));
            union.forEach(function (id) {
                var row = document.createElement('div'); row.className = 'selectedAlbum';
                var text = document.createElement('span');
                text.textContent = (knownAlbums[id] ? knownAlbums[id].Name + (knownAlbums[id].Cached ? ' (last known)' : '') :
                    'Album name unavailable') + ' - ' +
                    [exports.some(function (x) { return x.toLowerCase() === id; }) ? 'Export' : '',
                        direct.some(function (x) { return x.toLowerCase() === id; }) ? 'Direct' : '',
                        disabled.indexOf(id) !== -1 ? 'Disabled' : ''].filter(Boolean).join(' + ');
                row.appendChild(text);
                var button = document.createElement('button'); button.type = 'button'; button.className = 'raised button-submit'; button.textContent = 'Disable';
                button.setAttribute('aria-label', 'Disable ' + (knownAlbums[id] ? knownAlbums[id].Name : 'album'));
                button.classList.add('disableAlbum'); button.dataset.inactive = String(disabled.indexOf(id) !== -1);
                button.disabled = disabled.indexOf(id) !== -1 || busy || running();
                button.addEventListener('click', function () {
                    ['.albumIds', '.directAlbumIds'].forEach(function (selector) {
                        node(selector).value = ids(node(selector).value).filter(function (x) { return x.toLowerCase() !== id; }).join(', ');
                    });
                    node('.disabledAlbumIds').value = Array.from(new Set(ids(node('.disabledAlbumIds').value).concat(id))).join(', ');
                    if (!ids(node('.albumIds').value).length) node('.exportRefreshInterval').value = 'Disabled';
                    sync();
                    node('.albumSearch').focus();
                });
                row.appendChild(button);
                var remove = document.createElement('button'); remove.type = 'button'; remove.className = 'raised button-submit deleteAlbum'; remove.textContent = 'Delete';
                remove.setAttribute('aria-label', 'Delete ' + (knownAlbums[id] ? knownAlbums[id].Name : 'album'));
                remove.disabled = busy || !statusKnown || running() || unsaved();
                remove.addEventListener('click', function () {
                    if (busy || !statusKnown || running() || unsaved() || !lockKnown || settingsLocked || lockPending) return;
                    deletingAlbum = id;
                    node('.albumDeleteDescription').textContent = 'Delete ' + (knownAlbums[id] ? knownAlbums[id].Name : 'this saved album') + '?';
                    node('.albumDeleteVerification').checked = false;
                    node('.confirmAlbumDelete').disabled = true; node('.albumDeleteDialog').showModal();
                    node('.cancelAlbumDelete').focus();
                });
                row.appendChild(remove); node('.selectedAlbums').appendChild(row);
            });
            if (!union.length) node('.selectedAlbums').textContent = 'No albums saved.';
        }
        function sync() {
            view.querySelectorAll('.albums input').forEach(function (input) {
                input.checked = ids(node(input.dataset.mode === 'Direct' ? '.directAlbumIds' : '.albumIds').value)
                    .some(function (id) { return id.toLowerCase() === input.value.toLowerCase(); });
            });
            renderSelections(); applyFilter(); update();
        }
        function browse(value) {
            return requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/Albums') }).then(function (albums) {
                if (!current(value)) return;
                node('.albums').textContent = '';
                Object.keys(knownAlbums).forEach(function (id) { knownAlbums[id].Cached = true; });
                albums.forEach(function (album) {
                    knownAlbums[album.Id.toLowerCase()] = album;
                    var row = document.createElement('div'); row.className = 'albumRow'; row.dataset.name = album.Name.toLowerCase();
                    var text = document.createElement('span'); text.className = 'albumHeading'; text.textContent = album.Name + ' (' + album.AssetCount + ' assets)';
                    row.appendChild(text);
                    var choices = document.createElement('div'); choices.className = 'albumChoices';
                    ['Export', 'Direct'].forEach(function (mode) {
                        var label = document.createElement('label'), input = document.createElement('input');
                        input.type = 'checkbox'; input.value = album.Id; input.dataset.mode = mode;
                        input.setAttribute('aria-label', mode + ' ' + album.Name);
                        input.addEventListener('change', function () {
                            var target = node(mode === 'Direct' ? '.directAlbumIds' : '.albumIds');
                            var selected = ids(target.value).filter(function (id) { return id.toLowerCase() !== album.Id.toLowerCase(); });
                            if (input.checked) {
                                selected.push(album.Id);
                                node('.disabledAlbumIds').value = ids(node('.disabledAlbumIds').value).filter(function (id) {
                                    return id.toLowerCase() !== album.Id.toLowerCase();
                                }).join(', ');
                            } else {
                                var other = ids(node(mode === 'Direct' ? '.albumIds' : '.directAlbumIds').value);
                                if (!other.some(function (id) { return id.toLowerCase() === album.Id.toLowerCase(); }))
                                    node('.disabledAlbumIds').value = Array.from(new Set(ids(node('.disabledAlbumIds').value).concat(album.Id))).join(', ');
                            }
                            target.value = selected.join(', ');
                            if (!ids(node('.albumIds').value).length) node('.exportRefreshInterval').value = 'Disabled';
                            sync();
                        });
                        label.appendChild(input); label.appendChild(document.createTextNode(' ' + mode)); choices.appendChild(label);
                    });
                    row.appendChild(choices); node('.albums').appendChild(row);
                });
                sync();
                if (!albums.length) message('No albums are accessible to this Immich account.', 'warning');
            });
        }
        function checkConnection() { check('connection'); }
        function checkPermissions() { check('permissions'); }
        function check(kind) {
            if (unsaved()) { message('Save settings before checking.', 'warning'); return; }
            if (busy || !statusKnown || running()) return;
            busy = true; update(); loading.show();
            var value = epoch, connection = kind === 'connection';
            requestJson({ type:connection ? 'GET' : 'POST', url:ApiClient.getUrl(connection ? 'EmbyImmich/Connection' : 'EmbyImmich/Permissions') })
                .then(function () {
                    if (!current(value)) return;
                    if (connection) { baseError = ''; errorField = ''; }
                    else albumError = '';
                    message(connection ? 'Connection verified.' : 'Selected album permissions verified using sampled assets.');
                }).catch(function (error) {
                    if (current(value)) return fail(error, connection ? 'Connection failed' : 'Permission check failed', connection ? 'base' : 'albums', '.apiKey');
                }).then(function () {
                    if (current(value)) { busy = false; update(); return loadSetup(value); }
                }).then(function () { loading.hide(); });
        }
        this.applySettings = function (config) {
            node('.serverUrl').value = config.ServerUrl || ''; node('.apiKey').value = '';
            node('.allowHttp').checked = !!config.AllowInsecureHttp; node('.outputRoot').value = config.OutputRoot || '';
            node('.exportPhotos').checked = config.ExportPhotos !== false; node('.exportVideos').checked = config.ExportVideos !== false;
            node('.normalizeExportVideos').checked = config.NormalizeExportVideos !== false;
            node('.showSetupTools').checked = !!config.ShowSetupTools; node('.embyPublicUrl').value = config.EmbyPublicUrl || '';
            node('.albumIds').value = config.AlbumIds || ''; node('.directAlbumIds').value = config.DirectAlbumIds || '';
            node('.disabledAlbumIds').value = config.DisabledAlbumIds || '';
            node('.exportRefreshInterval').value = config.ExportRefreshInterval || 'Disabled';
            node('.exportRefreshTime').value = config.ExportRefreshTime || '09:00';
            node('.exportRefreshDay').value = config.ExportRefreshDay == null ? 1 : config.ExportRefreshDay;
            instance.setSaved(config); sync();
        };
        this.setSaved = function (config) {
            var firstLoad = !saved;
            imageRiskAcknowledged = config.ImageRiskAcknowledged === true;
            node('.confirmImageRisk').checked = imageRiskAcknowledged;
            if (firstLoad) {
                node('.acknowledgedImageRisk').open = !imageRiskAcknowledged;
                if (!imageRiskAcknowledged) node('.albumsSection').open = true;
            }
            if (!saved || saved.ServerUrl !== (config.ServerUrl || '') || node('.apiKey').value) {
                knownAlbums = {}; node('.albums').textContent = '';
            }
            (config.AlbumNames || []).forEach(function (album) {
                if (album.Id && typeof album.Name === 'string') {
                    var id = album.Id.toLowerCase();
                    if (!knownAlbums[id] || knownAlbums[id].Cached)
                        knownAlbums[id] = { Id:album.Id, Name:album.Name, Cached:true };
                }
            });
            saved = {
                ServerUrl:config.ServerUrl || '', AllowInsecureHttp:!!config.AllowInsecureHttp, OutputRoot:config.OutputRoot || '',
                ExportPhotos:config.ExportPhotos !== false, ExportVideos:config.ExportVideos !== false, DisableAdminPreview:true,
                NormalizeExportVideos:config.NormalizeExportVideos !== false,
                EnableNativeDirect:!!config.DirectAlbumIds, ShowSetupTools:!!config.ShowSetupTools, EmbyPublicUrl:config.EmbyPublicUrl || '',
                AlbumIds:config.AlbumIds || '', DirectAlbumIds:config.DirectAlbumIds || '', ExportRefreshInterval:config.ExportRefreshInterval || 'Disabled',
                DisabledAlbumIds:config.DisabledAlbumIds || '',
                ExportRefreshTime:config.ExportRefreshTime || '09:00', ExportRefreshDay:config.ExportRefreshDay == null ? 1 : config.ExportRefreshDay
            };
            node('.buildVersion').textContent = 'Version ' + (config.BuildVersion || 'unknown');
            buildVersion = config.BuildVersion || 'unknown';
            node('.apiKey').placeholder = config.HasApiKey ? '******** (saved)' : 'Enter Immich API key';
            node('.apiKeyState').textContent = config.HasApiKey ? 'An API key is saved. Leave blank to keep it; it is never returned to this page.' : 'No API key is saved.';
            renderSelections();
            update();
        };
        function workflow(value) {
            return loadSetup(value).then(function () {
                if (!current(value) || unsaved() || !setup || setup.ConnectionVerified) return;
                return requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/Connection') }).then(function () {
                    if (current(value)) { baseError = ''; errorField = ''; }
                }).catch(function (error) {
                    if (current(value)) return fail(error, 'Connection failed', 'base', '.apiKey');
                }).then(function () { if (current(value)) return loadSetup(value); });
            }).then(function () {
                if (!current(value) || unsaved() || !setup || !setup.ConnectionVerified) return;
                return browse(value).then(function () {
                    if (!current(value) || unsaved() || setup.PermissionsVerified || !(ids(saved.AlbumIds).length || ids(saved.DirectAlbumIds).length)) return;
                    return requestJson({ type:'POST', url:ApiClient.getUrl('EmbyImmich/Permissions') }).then(function () {
                        if (current(value)) albumError = '';
                    }).catch(function (error) {
                        if (current(value)) return fail(error, 'Permission check failed', 'albums');
                    }).then(function () { if (current(value)) return loadSetup(value); });
                }).catch(function (error) { if (current(value)) return fail(error, 'Could not load available albums', 'albums'); });
            });
        }
        view.querySelectorAll('.fieldNote').forEach(function (note) {
            var summary = note.querySelector('summary');
            var body = note.querySelector('.fieldNoteBody');
            var close = document.createElement('button');
            close.type = 'button'; close.className = 'raised button-submit closeFieldNote'; close.textContent = 'Close';
            body.appendChild(close);
            close.addEventListener('click', function () { note.open = false; summary.focus(); });
            note.addEventListener('keydown', function (event) {
                if (event.key === 'Escape' && note.open) {
                    event.preventDefault(); event.stopPropagation(); note.open = false; summary.focus();
                }
            });
        });
        view.querySelectorAll('.guidanceLink').forEach(function (link) {
            var dialog = node(link.getAttribute('href'));
            link.addEventListener('click', function (event) {
                event.preventDefault(); event.stopPropagation();
                if (!dialog.open) {
                    link.focus(); dialog.showModal();
                    dialog.querySelector('h2').focus();
                    dialog.scrollTop = 0;
                }
            });
            dialog.querySelector('.closeGuidance').addEventListener('click', function () { dialog.close(); });
            dialog.addEventListener('close', function () { if (visible) link.focus(); });
        });
        view.querySelectorAll('.reportFailure').forEach(function (button) {
            button.addEventListener('click', function () {
                var channel = button.dataset.operation;
                var item = job && job[channel + 'Status'];
                if (!statusKnown || !item || item.State !== 'Failed') {
                    message('The failure status changed. Read the channel status before reporting.', 'warning'); return;
                }
                openReport(button, channel, item);
            });
        });
        node('.reportIssue').addEventListener('click', function () { openReport(node('.reportIssue')); });
        node('.reportEnhancement').addEventListener('click', function () {
            openReport(node('.reportEnhancement'), null, null, 'Enhancement');
        });
        ['input', 'change'].forEach(function (eventName) {
            node('.failureReportDialog').addEventListener(eventName, function () {
                try { updateReport(); }
                catch (error) {
                    node('.failureReportDialog').close();
                    closeReport(); fail(error, 'Could not update sanitized issue report');
                }
            });
        });
        node('.openIssue').addEventListener('click', function () {
            if (!reportPack || !reportDraft || node('.openIssue').disabled || !node('.issueReviewed').checked) return;
            if (!draftMatchesReview()) {
                resetReportReview();
                return;
            }
            node('.issueDraft').hidden = false;
            reportOpening = true;
            try {
                window.open(reportDraft.Url, '_blank', 'noopener,noreferrer');
                // With noopener a successful open can return null; keep the reviewed link available.
                reportHelp('Continue on GitHub to sign in and submit. If no tab appears or sign-in loses the draft, use the reviewed issue link below.');
            } catch (error) {
                reportHelp('Your browser could not open GitHub. Use the reviewed issue link below to sign in and submit.');
            }
        });
        node('.issueDraft').addEventListener('click', function (event) {
            if (node('.openIssue').disabled || !node('.issueReviewed').checked || !draftMatchesReview()) {
                event.preventDefault();
                resetReportReview();
            } else reportOpening = true;
        });
        node('.copyIssue').addEventListener('click', function () {
            var expectedPack = reportPack, text = node('.issueFullPreview').value;
            function manualCopy(message) {
                if (reportPack !== expectedPack || node('.issueFullPreview').value !== text) return;
                node('.issueDiagnostics').open = true;
                node('.issueFullPreview').focus(); node('.issueFullPreview').select();
                reportHelp(message + ' Copy the selected full report manually.');
            }
            var clipboard = navigator.clipboard;
            if (!clipboard || typeof clipboard.writeText !== 'function') {
                manualCopy('Clipboard access is unavailable.');
                return;
            }
            Promise.resolve().then(function () { return clipboard.writeText(text); }).then(function () {
                if (reportPack === expectedPack && node('.issueFullPreview').value === text)
                    reportHelp('Full reviewed report copied. Paste it into the GitHub issue only if needed.');
            }, function () {
                manualCopy('Could not copy to the clipboard.');
            });
        });
        node('.closeFailureReport').addEventListener('click', function () { node('.failureReportDialog').close(); });
        node('.failureReportDialog').addEventListener('close', function () {
            if (!node('.failureReportDialog').open) closeReport();
        });
        node('form').addEventListener('input', update);
        node('form').addEventListener('change', update);
        function browseServerDirectory(selector, instruction) {
            if (busy || !statusKnown || running() || !lockKnown || settingsLocked || lockPending) return;
            if (typeof require !== 'function') { message('Emby folder browsing is unavailable. Enter the server path manually.', 'warning'); return; }
            var value = epoch;
            require(['directorybrowser'], function (DirectoryBrowser) {
                if (!current(value) || busy || !statusKnown || running() || !lockKnown || settingsLocked || lockPending) return;
                try {
                    var picker = new DirectoryBrowser();
                    picker.show({
                        header:'Select an Emby server directory',
                        instruction:instruction,
                        validateWriteable:true,
                        callback:function (path) {
                            picker.close();
                            if (!path || !current(value) || busy || !statusKnown || running() || !lockKnown || settingsLocked || lockPending) return;
                            node(selector).value = path;
                            node(selector).dispatchEvent(new Event('input', { bubbles:true }));
                        }
                    });
                } catch (error) { message('Emby folder browsing is unavailable. Enter the server path manually.', 'warning'); }
            }, function () { if (current(value)) message('Emby folder browsing is unavailable. Enter the server path manually.', 'warning'); });
        }
        node('.browseOutputRoot').addEventListener('click', function () {
            browseServerDirectory('.outputRoot', 'Choose an existing, empty directory dedicated to EmbyImmich Export.');
        });
        node('.albumSearch').addEventListener('input', applyFilter);
        node('form').addEventListener('submit', function (event) {
            event.preventDefault();
            if (busy || !statusKnown || running() || !lockKnown || settingsLocked || lockPending) return;
            var config = values(), value = epoch, key = node('.apiKey').value;
            var submitter = event.submitter || view.activeElement || document.activeElement;
            var savedSection = submitter && submitter.closest ? submitter.closest('.immichPanel') : null;
            pollGeneration++; clearTimeout(jobTimer);
            redactionKey = key; config.ApiKey = key; busy = true; update(); loading.show();
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl('EmbyImmich/Settings'), data:JSON.stringify(config) })
                .then(function (response) {
                    if (!current(value)) return;
                    lockKnown = false; instance.setSaved(response);
                    if (node('.apiKey').value === key) node('.apiKey').value = '';
                    baseError = ''; albumError = ''; errorField = ''; update();
                    message(unsaved() ? 'Settings saved; newer edits are not saved.' : 'Settings saved.');
                    return workflow(value);
                }).then(function () {
                    if (!current(value) || unsaved() || baseError || albumError || !savedSection) return;
                    if (savedSection.matches('.baseSetup') && setup && setup.ConnectionVerified ||
                        savedSection.matches('.albumsSection') && (ids(saved.AlbumIds).length || ids(saved.DirectAlbumIds).length) &&
                        setup && setup.PermissionsVerified) savedSection.open = false;
                }).catch(function (error) {
                    if (!current(value)) return;
                    return fail(error, 'Could not save settings', 'base',
                        !node('.serverUrl').validity.valid ? '.serverUrl' :
                            error && (error.status === 401 || error.status === 403) ? '.apiKey' : '')
                        .then(function () {
                            return requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/Settings') }).then(function (response) {
                                if (current(value)) instance.setSaved(response);
                            }, function (reloadError) {
                                if (current(value)) return fail(reloadError, 'Could not reload settings after the failed save', 'base');
                            });
                        });
                }).then(function () {
                    if (current(value)) { busy = false; update(); poll(value); } loading.hide();
                });
        });
        node('.testConnection').addEventListener('click', checkConnection);
        node('.testPermissions').addEventListener('click', checkPermissions);
        node('.confirmImageRisk').addEventListener('change', update);
        node('.chooseAlbumsLocked').addEventListener('click', function () {
            if (imageRiskAcknowledged) return;
            node('.imageRiskRequiredDialog').showModal();
            node('.reviewImageRisk').focus();
        });
        node('.reviewImageRisk').addEventListener('click', function () {
            node('.imageRiskRequiredDialog').close();
            node('.albumsSection').open = true;
            node('.acknowledgedImageRisk').open = true;
            node('.imageRiskSummary').focus();
        });
        node('.closeImageRiskRequired').addEventListener('click', function () {
            node('.imageRiskRequiredDialog').close();
            node('.chooseAlbumsLocked').focus();
        });
        node('.acknowledgeImageRisk').addEventListener('click', function () {
            if (busy || !statusKnown || running() || imageRiskAcknowledged || !node('.confirmImageRisk').checked) return;
            var value = epoch; busy = true; update();
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl('EmbyImmich/ImageRisk/Acknowledge'),
                data:JSON.stringify({ Understood:true }) }).then(function (response) {
                if (!current(value)) return;
                if (!response || response.ImageRiskAcknowledged !== true) throw new Error('Acknowledgment was not saved.');
                imageRiskAcknowledged = true;
                node('.confirmImageRisk').checked = true;
                node('.acknowledgedImageRisk').open = false;
                node('.imageRiskSummary').focus();
            }).catch(function (error) {
                if (current(value)) return fail(error, 'Could not save the image exposure acknowledgment');
            }).then(function () { if (current(value)) { busy = false; update(); } });
        });
        node('.settingsUnlock').addEventListener('input', function () {
            if (busy || !statusKnown || running() || !lockKnown || lockPending) { update(); return; }
            var value = epoch, requested = !node('.settingsUnlock').checked;
            lockPending = true; lockKnown = false; lockError = false; lockGeneration++; update();
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl('EmbyImmich/SettingsLock'),
                data:JSON.stringify({ Locked:requested }) }).then(function (response) {
                if (!current(value)) return;
                if (!response || typeof response.Locked !== 'boolean') throw new Error('Invalid settings lock response.');
                settingsLocked = response.Locked; lockKnown = true;
            }).catch(function (error) {
                if (current(value)) return fail(error, 'Could not change settings lock; checking server state');
            }).then(function () {
                if (current(value)) { lockPending = false; update(); readLock(value); }
            });
        });
        node('.browseAlbums').addEventListener('click', function () {
            if (unsaved()) { message('Save settings before browsing Immich albums.', 'warning'); return; }
            if (busy || running() || !statusKnown) return;
            var value = epoch; busy = true; update(); loading.show();
            browse(value).catch(function (error) {
                if (current(value)) return fail(error, 'Could not browse Immich albums', 'albums');
            }).then(function () { if (current(value)) { busy = false; update(); } loading.hide(); });
        });
        function start(operation) {
            if (!imageRiskAcknowledged) { message('Acknowledge the cached-image exposure before refreshing.', 'warning'); return; }
            if (unsaved()) { message('Save settings before refreshing.', 'warning'); return; }
            if (busy || !statusKnown || running()) return;
            if (operation !== 'Direct' && !hasExportRoot()) {
                message(node('.exportSetupNotice').textContent, 'warning'); return;
            }
            if (operation === 'Both' && !bothEligible()) {
                message('Save and verify setup, select albums for both channels and enable Export media first.', 'warning'); return;
            }
            if (!ids(operation === 'Direct' ? saved.DirectAlbumIds : saved.AlbumIds).length) { message('Select albums for this channel and save first.', 'warning'); return; }
            if (!window.confirm(operation === 'Both' ?
                'Refresh Export, then Direct, for the saved albums? Emby runs them sequentially even if you leave this page. Cancel stops the remaining channel. Existing unmanaged and modified export files will be retained.' :
                'Refresh ' + operation + ' for the saved albums? Existing unmanaged and modified export files will be retained.')) return;
            var value = epoch; busy = true; statusKnown = false; update();
            pollGeneration++; clearTimeout(jobTimer);
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl('EmbyImmich/Refresh/Start'), data:JSON.stringify({ Operation:operation }) })
                .then(function () { if (current(value)) message('Refresh accepted by Emby. You may leave this page.'); })
                .catch(function (error) { if (current(value)) return fail(error, 'Could not confirm refresh start; checking server status before any retry'); })
                .then(function () { if (current(value)) { busy = false; update(); poll(value); } });
        }
        node('.exportAlbums').addEventListener('click', function () { start('Export'); });
        node('.refreshDirect').addEventListener('click', function () { start('Direct'); });
        node('.refreshBoth').addEventListener('click', function () { start('Both'); });
        node('.reviewConversions').addEventListener('click', function () {
            if (job && job.State === 'AwaitingApproval') {
                if (!node('.conversionDialog').open) node('.conversionDialog').showModal();
            } else start('Export');
        });
        node('.conversionDialog').addEventListener('cancel', function (event) { event.preventDefault(); });
        function decideConversions(approved) {
            if (busy || !statusKnown || !job || job.State !== 'AwaitingApproval' || !job.ConversionReviewId) return;
            var value = epoch, reviewId = job.ConversionReviewId;
            busy = true; update(); pollGeneration++; clearTimeout(jobTimer);
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl('EmbyImmich/Refresh/ConversionDecision'),
                data:JSON.stringify({ ReviewId:reviewId, Approve:approved }) })
                .catch(function (error) { if (current(value)) return fail(error, 'Could not confirm conversion decision; checking server status'); })
                .then(function () { if (current(value)) { busy = false; update(); poll(value); } });
        }
        node('.acceptConversions').addEventListener('click', function () { decideConversions(true); });
        node('.skipConversions').addEventListener('click', function () { decideConversions(false); });
        node('.cancelConversions').addEventListener('click', function () {
            var conversion = job && job.ConversionStatus;
            if (busy || !statusKnown || !conversion || conversion.State !== 'Running') return;
            var value = epoch;
            busy = true; update(); pollGeneration++; clearTimeout(jobTimer);
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl('EmbyImmich/Conversion/Cancel'),
                data:JSON.stringify({ Id:conversion.Id }) })
                .catch(function (error) { if (current(value)) return fail(error, 'Could not confirm conversion cancellation; checking server status'); })
                .then(function () { if (current(value)) { busy = false; update(); poll(value); } });
        });
        node('.resumeConversions').addEventListener('click', function () {
            if (busy || !statusKnown || running()) return;
            var value = epoch;
            busy = true; update(); pollGeneration++; clearTimeout(jobTimer);
            requestJson({ type:'POST', url:ApiClient.getUrl('EmbyImmich/Conversion/Start') })
                .catch(function (error) { if (current(value)) return fail(error, 'Could not start conversions; checking server status'); })
                .then(function () { if (current(value)) { busy = false; update(); poll(value); } });
        });
        node('.cancelRefresh').addEventListener('click', function () {
            if (busy || !statusKnown || !job || (job.State !== 'Running' && job.State !== 'AwaitingApproval')) return;
            var value = epoch, id = job.Id;
            busy = true; update(); pollGeneration++; clearTimeout(jobTimer);
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl('EmbyImmich/Refresh/Cancel'),
                data:JSON.stringify({ Id:id }) })
                .catch(function (error) { if (current(value)) return fail(error, 'Could not confirm cancellation; checking the same refresh status'); })
                .then(function () { if (current(value)) { busy = false; update(); poll(value); } });
        });
        function openReset(preserve) {
            if (busy || !statusKnown || running() || !lockKnown || settingsLocked || lockPending) return;
            if (unsaved() && !window.confirm('Discard unsaved changes before resetting?')) return;
            resetLibrariesOnly = preserve;
            node('#immichResetTitle').textContent = preserve ? 'Verify Reset Immich Libraries' : 'Verify Factory Reset';
            node('.resetDescription').textContent = preserve ?
                'This removes proven plugin-created Immich libraries and their unshared indexed items in Emby. Library, album and directory selections are cleared in the plugin. The server connection, keys and personal eligibility are preserved; scheduling is disabled. Unrelated libraries and Immich originals are never changed.' :
                'This clears plugin settings and removes proven plugin-created Immich libraries in Emby only. Unrelated libraries and Immich originals are never changed.';
            node('.resetAcknowledgment').textContent = preserve ?
                'I authorize removing plugin-created Emby libraries and clearing library, album and directory selections. Local media is deleted only if selected above.' :
                'I understand and authorize resetting plugin settings and plugin-created Emby libraries, including local contents only if selected above.';
            node('.confirmReset').textContent = preserve ? 'Reset Immich Libraries' : 'Run Factory Reset';
            node('.resetVerification').checked = false; node('.dropResetContents').checked = false;
            update(); node('.resetDialog').showModal(); node('.cancelReset').focus();
        }
        node('.resetSettings').addEventListener('click', function () { openReset(false); });
        node('.resetLibraries').addEventListener('click', function () { openReset(true); });
        node('.albumDeleteVerification').addEventListener('change', function () {
            node('.confirmAlbumDelete').disabled = !node('.albumDeleteVerification').checked || busy || running() || !statusKnown;
        });
        node('.cancelAlbumDelete').addEventListener('click', function () { node('.albumDeleteDialog').close(); deletingAlbum = null; });
        node('.confirmAlbumDelete').addEventListener('click', function () {
            if (!deletingAlbum || !node('.albumDeleteVerification').checked || busy || running() || !statusKnown || unsaved() ||
                !lockKnown || settingsLocked || lockPending) return;
            var id = deletingAlbum, value = epoch;
            node('.albumDeleteDialog').close(); busy = true; update(); loading.show();
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl('EmbyImmich/Albums/Delete'),
                data:JSON.stringify({ AlbumId:id, Confirm:true, ConfirmContents:true }) }).then(function (response) {
                if (!current(value)) return;
                instance.applySettings(response); message(response.ResetMessage); albumError = '';
            }).catch(function (error) {
                if (!current(value)) return;
                return fail(error, 'Album deletion did not finish; resolve the error before retrying', 'albums').then(function () {
                    return requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/Settings') }).then(function (response) {
                        if (current(value)) instance.applySettings(response);
                    }, function (reloadError) { return fail(reloadError, 'Could not reload the saved album state after deletion failed', 'albums'); });
                });
            }).then(function () {
                if (!current(value)) return;
                busy = false; deletingAlbum = null; sync(); return poll(value).then(function () { return loadSetup(value); });
            }).then(function () { loading.hide(); }, function (error) {
                loading.hide();
                if (current(value)) { busy = false; sync(); return fail(error, 'Could not reload album deletion status', 'albums'); }
            });
        });
        node('.resetVerification').addEventListener('change', update);
        node('.cancelReset').addEventListener('click', function () { node('.resetDialog').close(); });
        node('.confirmReset').addEventListener('click', function () {
            if (!visible || busy || !statusKnown || running() || !node('.resetDialog').open || !node('.resetVerification').checked ||
                !lockKnown || settingsLocked || lockPending) return;
            var value = epoch, before = JSON.stringify(values()), key = node('.apiKey').value;
            var drop = node('.dropResetContents').checked;
            var preserve = resetLibrariesOnly;
            pollGeneration++; clearTimeout(jobTimer);
            node('.resetDialog').close(); busy = true; update(); loading.show();
            requestJson({ type:'POST', contentType:'application/json', url:ApiClient.getUrl(preserve ? 'EmbyImmich/Libraries/Reset' : 'EmbyImmich/Settings/Reset'),
                data:JSON.stringify({ Confirm:true, ConfirmLibraries:true, DropContents:drop }) }).then(function (response) {
                if (!current(value)) return;
                if (!response.ResetMessage) throw new Error('The server did not verify the library reset.');
                knownAlbums = {}; node('.albums').textContent = ''; initialized = false; baseError = ''; albumError = ''; lastJobKey = null;
                if (JSON.stringify(values()) === before && node('.apiKey').value === key) instance.applySettings(response);
                else instance.setSaved(response);
                message(response.ResetMessage);
                return loadSetup(value).then(function () {
                    if (!current(value) || unsaved() || !setup || !setup.ConnectionVerified) return;
                    return browse(value).catch(function (error) {
                        if (current(value)) return fail(error, 'Cleanup finished, but available Immich albums could not be reloaded', 'albums');
                    });
                });
            }).catch(function (error) {
                if (!current(value)) return;
                return fail(error, 'Cleanup did not finish; check libraries, managed content, and saved selections before retrying')
                    .then(function () {
                        return requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/Settings') }).then(function (response) {
                            if (!current(value)) return;
                            if (JSON.stringify(values()) === before && node('.apiKey').value === key) instance.applySettings(response);
                            else instance.setSaved(response);
                        }, function (reloadError) {
                            if (current(value)) return fail(reloadError, 'Could not reload settings after cleanup');
                        });
                    });
            })
                .then(function () {
                    if (current(value)) {
                        busy = false; update(); poll(value);
                    }
                    loading.hide();
                });
        });
        this.onLoad = function () {
            visible = true; epoch++; saved = null; setup = null; job = null; busy = false; statusKnown = false;
            node('.legacyLibraries').hidden = true; node('.legacyLibraryNames').textContent = '';
            imageRiskAcknowledged = false; node('.confirmImageRisk').checked = false;
            reportPaused = false;
            settingsLocked = true; lockKnown = false; lockPending = false; lockError = false; lockGeneration++;
            initialized = false; lastJobKey = null; baseError = ''; albumError = ''; errorField = '';
            knownAlbums = {}; node('.albums').textContent = ''; message(''); update();
            restoreReport();
            var value = epoch, canReadAlbums = false; loading.show();
            poll(value);
            requestJson({ type:'GET', url:ApiClient.getUrl('EmbyImmich/Settings') }).then(function (config) {
                if (!current(value)) return;
                canReadAlbums = !!config.HasApiKey && !!config.ServerUrl;
                instance.applySettings(config); return loadSetup(value);
            }).then(function () {
                if (!current(value) || !canReadAlbums || unsaved()) return;
                return browse(value).catch(function (error) {
                    if (current(value)) return fail(error, 'Could not load saved album names', 'albums');
                });
            }).catch(function (error) { if (current(value)) return fail(error, 'Could not load settings', 'base'); })
                .then(function () { loading.hide(); });
        };
        this.onLeave = function () {
            reportPaused = true;
            retainedReport = reportOpening && reportPack && node('.issueReviewed').checked && draftMatchesReview() ? {
                Pack:JSON.parse(JSON.stringify(reportPack)), Json:node('#immichFailureDiagnostics').value,
                Url:reportDraft.Url, Opener:reportOpener, DefaultTitle:reportDefaultTitle
            } : null;
            visible = false; epoch++; clearTimeout(jobTimer);
            if (node('.failureReportDialog').open) node('.failureReportDialog').close();
            closeReport();
            view.querySelectorAll('.guidanceDialog[open]').forEach(function (dialog) { dialog.close(); });
            if (node('.conversionDialog').open) node('.conversionDialog').close();
            if (node('.resetDialog').open) node('.resetDialog').close();
            node('.resetVerification').checked = false;
            if (node('.albumDeleteDialog').open) node('.albumDeleteDialog').close();
            if (node('.imageRiskRequiredDialog').open) node('.imageRiskRequiredDialog').close();
            node('.albumDeleteVerification').checked = false; deletingAlbum = null;
        };
    }
    Object.assign(View.prototype, BaseView.prototype);
    View.prototype.onResume = function () { BaseView.prototype.onResume.apply(this, arguments); this.onLoad(); };
    View.prototype.onPause = function () { this.onLeave(); BaseView.prototype.onPause.apply(this, arguments); };
    return View;
});
