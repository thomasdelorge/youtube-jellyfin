/* FaserF Universal Jellyfin Plugin UI Kit (Zero-Dependency ES/Global Helper) */
(function (globalScope) {
  'use strict';

  function initTabs(root, opts) {
    if (!root) return;
    var tabs = root.querySelectorAll('[data-fj-tab]');
    var panels = root.querySelectorAll('[data-fj-panel]');
    function activate(id) {
      tabs.forEach(function (t) {
        t.classList.toggle('active', t.getAttribute('data-fj-tab') === id);
      });
      panels.forEach(function (p) {
        p.classList.toggle('active', p.getAttribute('data-fj-panel') === id);
      });
      if (opts && typeof opts.onChange === 'function') {
        opts.onChange(id);
      }
    }
    tabs.forEach(function (t) {
      t.addEventListener('click', function () {
        activate(t.getAttribute('data-fj-tab'));
      });
    });
    if (opts && opts.defaultTab) {
      activate(opts.defaultTab);
    } else if (tabs.length > 0) {
      activate(tabs[0].getAttribute('data-fj-tab'));
    }
    return { activate: activate };
  }

  function showToast(message, variant) {
    var existing = document.querySelector('.fj-toast');
    if (existing) existing.remove();
    var el = document.createElement('div');
    el.className = 'fj-toast';
    if (variant === 'error') el.style.borderColor = 'rgba(239,68,68,0.65)';
    if (variant === 'ok') el.style.borderColor = 'rgba(34,197,94,0.65)';
    el.textContent = message;
    document.body.appendChild(el);
    setTimeout(function () {
      if (el.parentNode) el.remove();
    }, 3200);
  }

  function apiFetch(path, options) {
    var apiClient = globalScope.ApiClient;
    var url = apiClient && typeof apiClient.getUrl === 'function' ? apiClient.getUrl(path) : path;
    var headers = Object.assign({ 'Content-Type': 'application/json' }, (options && options.headers) || {});
    if (apiClient && typeof apiClient.accessToken === 'function' && apiClient.accessToken()) {
      headers['X-Emby-Token'] = apiClient.accessToken();
    }
    return fetch(url, Object.assign({}, options || {}, { headers: headers })).then(function (resp) {
      if (!resp.ok) {
        return resp.text().then(function (txt) {
          throw new Error('HTTP ' + resp.status + ': ' + (txt || resp.statusText));
        });
      }
      var ct = resp.headers.get('content-type') || '';
      return ct.indexOf('json') >= 0 ? resp.json() : resp.text();
    });
  }

  function renderStatsGrid(container, stats) {
    if (!container) return;
    container.innerHTML = '';
    var grid = document.createElement('div');
    grid.className = 'fj-grid';
    (stats || []).forEach(function (st) {
      var card = document.createElement('div');
      card.className = 'fj-card';
      var label = document.createElement('div');
      label.className = 'fj-stat-label';
      label.textContent = st.label || '';
      var val = document.createElement('div');
      val.className = 'fj-stat-val';
      val.textContent = String(st.value ?? '0');
      card.appendChild(label);
      card.appendChild(val);
      if (st.sub) {
        var sub = document.createElement('div');
        sub.className = 'fj-card-sub';
        sub.style.margin = '4px 0 0';
        sub.textContent = st.sub;
        card.appendChild(sub);
      }
      grid.appendChild(card);
    });
    container.appendChild(grid);
  }

  function escHtml(val) {
    return String(val == null ? '' : val)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  globalScope.FaserFJellyfinUI = {
    initTabs: initTabs,
    showToast: showToast,
    apiFetch: apiFetch,
    renderStatsGrid: renderStatsGrid,
    escHtml: escHtml
  };
})(typeof window !== 'undefined' ? window : globalThis);
