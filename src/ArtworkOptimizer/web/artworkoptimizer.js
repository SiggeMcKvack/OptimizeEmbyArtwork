define(['baseView', 'loading', 'emby-input', 'emby-button', 'emby-checkbox', 'emby-scroller'], function (BaseView, loading) {
    'use strict';

    var PluginId = '6f0c2c1e-7a3b-4b8e-9a51-3f4d2b8a9c11';
    var DryRunUrl = 'ArtworkOptimizer/DryRun';
    var PollMs = 1000;
    var RetryMs = 5000;

    function toast(text) {
        require(['toast'], function (t) { t(text); });
    }

    function readForm(view, config) {
        config.CompressJpeg = view.querySelector('.chkCompressJpeg').checked;
        config.JpegQuality = parseInt(view.querySelector('.txtJpegQuality').value, 10);
        config.CompressPng = view.querySelector('.chkCompressPng').checked;
        config.PngLevel = parseInt(view.querySelector('.txtPngLevel').value, 10);
        config.MinSavingsPercent = parseInt(view.querySelector('.txtMinSavings').value, 10);
        config.MaxWidth = config.MaxWidth || {};
        view.querySelectorAll('[data-width]').forEach(function (input) {
            config.MaxWidth[input.getAttribute('data-width')] = parseInt(input.value, 10);
        });
        return config;
    }

    function fillForm(view, config) {
        view.querySelector('.chkCompressJpeg').checked = config.CompressJpeg;
        view.querySelector('.txtJpegQuality').value = config.JpegQuality;
        view.querySelector('.chkCompressPng').checked = config.CompressPng;
        view.querySelector('.txtPngLevel').value = config.PngLevel;
        view.querySelector('.txtMinSavings').value = config.MinSavingsPercent;
        view.querySelectorAll('[data-width]').forEach(function (input) {
            input.value = config.MaxWidth[input.getAttribute('data-width')];
        });
    }

    function sizes(before, after) {
        var mb = function (b) { return (b / 1048576).toFixed(1) + ' MB'; };
        var text = mb(before) + ' → ' + mb(after);
        if (before > 0) text += ' (' + Math.round((1 - after / before) * 100) + '% smaller)';
        return text;
    }

    function images(n) {
        return n + (n === 1 ? ' image' : ' images');
    }

    function listItem(title, text) {
        var item = document.createElement('div');
        item.className = 'listItem listItem-border';
        var body = document.createElement('div');
        body.className = 'listItemBody two-line';
        var primary = document.createElement('div');
        primary.className = 'listItemBodyText';
        primary.textContent = title;
        var secondary = document.createElement('div');
        secondary.className = 'listItemBodyText secondary';
        secondary.textContent = text;
        body.appendChild(primary);
        body.appendChild(secondary);
        item.appendChild(body);
        return item;
    }

    function renderStatus(view, status) {
        var statusElem = view.querySelector('.dryRunStatus');
        var progress = view.querySelector('.dryRunProgress');
        var resultElem = view.querySelector('.dryRunResult');

        view.querySelector('.btnRunDryRun').classList.toggle('hide', status.IsRunning);
        view.querySelector('.btnCancelDryRun').classList.toggle('hide', !status.IsRunning);
        progress.classList.toggle('hide', !status.IsRunning);
        progress.value = status.Progress || 0;
        resultElem.innerHTML = '';

        if (status.IsRunning) {
            statusElem.textContent = 'Running… ' + Math.floor(status.Progress || 0) + '%';
            return;
        }
        if (status.Cancelled) {
            statusElem.textContent = 'Cancelled.';
            return;
        }
        if (status.Error) {
            statusElem.textContent = 'Failed: ' + status.Error + ' (details in the server log)';
            return;
        }
        var result = status.Result;
        if (!result) {
            statusElem.textContent = 'Not run since Emby started.';
            return;
        }

        statusElem.textContent = 'Finished ' + new Date(status.FinishedAt).toLocaleString() + ': ' + images(result.Optimized) +
            ' would change, ' + sizes(result.BytesBefore, result.BytesAfter) + '. Each image is listed in the server log.';
        Object.keys(result.Categories).map(function (name) {
            var c = result.Categories[name];
            return { name: name, images: c.Images, before: c.BytesBefore, after: c.BytesAfter };
        }).sort(function (a, b) {
            return (b.before - b.after) - (a.before - a.after); // largest savings first
        }).forEach(function (c) {
            var label = view.querySelector('[data-width="' + c.name + '"]').getAttribute('label');
            resultElem.appendChild(listItem(label, images(c.images) + ', ' + sizes(c.before, c.after)));
        });
        resultElem.appendChild(listItem('Not changed',
            result.BelowThreshold + ' below min. savings · ' + result.AlreadyDone + ' already done · ' + result.Skipped +
            ' skipped · ' + result.Remote + ' not downloaded yet · ' + result.Failed + ' failed'));
    }

    function View(view, params) {
        BaseView.apply(this, arguments);
        view.querySelector('form').addEventListener('submit', this.onSubmit.bind(this));
        view.querySelector('.btnRunDryRun').addEventListener('click', this.runDryRun.bind(this));
        view.querySelector('.btnCancelDryRun').addEventListener('click', this.cancelDryRun.bind(this));
    }

    Object.assign(View.prototype, BaseView.prototype);

    View.prototype.onSubmit = function (e) {
        e.preventDefault();
        loading.show();
        var view = this.view;
        ApiClient.getPluginConfiguration(PluginId).then(function (config) {
            return ApiClient.updatePluginConfiguration(PluginId, readForm(view, config));
        }).then(function () {
            loading.hide();
            toast('Settings saved');
        }, function () {
            loading.hide();
            toast('Saving failed');
        });
    };

    View.prototype.runDryRun = function () {
        var view = this.view;
        var instance = this;
        var form = view.querySelector('form');
        if (!form.reportValidity()) return;

        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl(DryRunUrl),
            data: JSON.stringify(readForm(view, {})),
            contentType: 'application/json'
        }).then(function () {
            instance.poll();
        }, function () {
            toast('Could not start the dry run');
        });
    };

    View.prototype.cancelDryRun = function () {
        var instance = this;
        ApiClient.ajax({ type: 'POST', url: ApiClient.getUrl(DryRunUrl + '/Cancel') }).then(function () {
            instance.poll();
        }, function () {
            toast('Could not cancel the dry run');
        });
    };

    /** Refreshes the dry run status, and keeps doing so every second while a run is going. */
    View.prototype.poll = function () {
        var instance = this;
        clearTimeout(instance.pollTimer);
        // Only the newest poll chain continues, so a request still in flight can't start a second one.
        var generation = instance.pollGeneration = (instance.pollGeneration || 0) + 1;
        ApiClient.getJSON(ApiClient.getUrl(DryRunUrl)).then(function (status) {
            if (generation !== instance.pollGeneration) return;
            renderStatus(instance.view, status);
            if (status.IsRunning) instance.pollTimer = setTimeout(instance.poll.bind(instance), PollMs);
        }, function () {
            // A failed request (e.g. a network blip) must not leave the page stuck on "Running": try again.
            if (generation !== instance.pollGeneration) return;
            instance.view.querySelector('.dryRunStatus').textContent = 'Could not get the dry run status; retrying…';
            instance.pollTimer = setTimeout(instance.poll.bind(instance), RetryMs);
        });
    };

    View.prototype.onResume = function (options) {
        BaseView.prototype.onResume.apply(this, arguments);
        var view = this.view;
        ApiClient.getPluginConfiguration(PluginId).then(function (config) {
            fillForm(view, config);
        });
        this.poll();
    };

    View.prototype.onPause = function () {
        BaseView.prototype.onPause.apply(this, arguments);
        this.pollGeneration = (this.pollGeneration || 0) + 1; // drops responses still in flight
        clearTimeout(this.pollTimer);
    };

    return View;
});
