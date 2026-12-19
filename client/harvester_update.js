/*
 * kmm_uakino: кнопка «Оновити (N)» і автоперемикання джерела — звичайна Lampa (v18, 2026-12-19).
 *
 * v18: у заголовку повністю видно назву джерела (і поточний балансер: «UAkinoTV · ASHDI»),
 * у фільтрі «Сезон: Сезон 1» стало «Сезон: 1», а кнопка «Оновити» більше не стрибає
 * (фіксоване місце в кінці рядка, лічильник у власному полі сталої ширини).
 *
 * Чому v16 не перемикала: сервер тримає поточне джерело для кожної картки, а параметр b= і
 * зміна comp.url до нього не доходять (онлайн-плагін Lampac будує запит сам). Тепер «Оновити»
 * спершу робить GET /lite/kmm_uakino/next (сервер переводить картку на наступний балансер),
 * а потім перезапускає онлайн-компонент. Потрібен модуль з гілки claude/project-thread-w5ihbd.
 */
(function () {
  'use strict';
  if (window.kmmRefreshPluginLoaded_v18) return;
  window.kmmRefreshPluginLoaded_v18 = true;
 
  var BALANCER = 'kmm_uakino';
  var HOST = (function () {
    if (window.kmm_uakino_host) return String(window.kmm_uakino_host).replace(/\/+$/, '');
    try {
      var src = document.currentScript && document.currentScript.src;
      var m = src && src.match(/^(https?:\/\/[^\/]+)/);
      if (m) return m[1];
    } catch (e) {}
    return 'http://91.238.104.117:9118';
  })();
 
  var Lampa = window.Lampa;
 
  window.kmm_uakino_stats = window.kmm_uakino_stats || {};
  window.kmm_uakino_fetching = window.kmm_uakino_fetching || {};
  window.kmm_uakino_auto = window.kmm_uakino_auto || {};
 
  function sanitizeActivity(act) {
    if (!act || !act.activity) return;
    function decycle(obj) {
      var cache = [];
      return JSON.parse(JSON.stringify(obj, function (key, value) {
        if (typeof value === 'object' && value !== null) {
          if (cache.indexOf(value) !== -1) return;
          if (typeof Element !== 'undefined' && value instanceof Element) return;
          if (typeof jQuery !== 'undefined' && value instanceof jQuery) return;
          cache.push(value);
        }
        return value;
      }));
    }
    try {
      if (act.movie) act.movie = decycle(act.movie);
      if (act.activity && act.activity.movie) act.activity.movie = decycle(act.activity.movie);
    } catch (e) {}
  }
 
  function getMovieData(act) {
    if (!act) return { id: null, isTv: 0 };
    var movieObj = act.movie || (act.activity ? act.activity.movie : null) || (act.activity ? act.activity.data : null) || {};
    var mId = movieObj.id;
    var isTv = (movieObj.name || movieObj.original_name) ? 1 : 0;
    if (!mId && act.activity) {
      var uTxt = act.activity.url || '';
      var sTxt = act.activity.source || '';
      var matchId = uTxt.match(/[?&]id=(\d+)/) || sTxt.match(/[?&]id=(\d+)/);
      if (matchId) mId = matchId[1];
      if (uTxt.indexOf('serial=1') > -1 || sTxt.indexOf('serial=1') > -1) isTv = 1;
    }
    return { id: mId, isTv: isTv };
  }
 
  function isUakinoActive(act) {
    if (!act || !act.activity) return false;
    if (act.component && act.component !== 'lampac') return false;
    if (Lampa.Storage.get('active_balanser', '') === BALANCER) return true;
    var comp = act.activity;
    if ((comp.source && String(comp.source).indexOf(BALANCER) > -1) || (comp.url && String(comp.url).indexOf(BALANCER) > -1)) return true;
    var render = comp.render ? comp.render() : null;
    return !!(render && $(render).find('.filter--sort').text().toLowerCase().indexOf('uakino') > -1);
  }
 
  // ---- Заголовок фільтра ----
  // Lampa показує вибране через Utils.shortText(..., 25): назва обрізається посередині
  // («Сезон: Сезо... закадр...»), а онлайн-плагін ще й додає «Сезон: » до назви «Сезон 1».
  // Підміняємо chosen() у кожного нового Lampa.Filter: прибираємо повтор і віддаємо повний текст,
  // а обрізання (лише в кінці) лишаємо CSS.
  function escapeRe(str) { return String(str).replace(/[.*+?^${}()|[\]\\]/g, '\\$&'); }

  function seasonWords() {
    var words = ['Сезон', 'Season'];
    try {
      var tr = Lampa.Lang.translate('torrent_serial_season');
      if (tr && tr !== 'torrent_serial_season') words.unshift(tr);
    } catch (e) {}
    return words;
  }

  function cleanChoice(item) {
    var text = String(item == null ? '' : item);
    var m = text.match(/^([^:]+):\s*(.*)$/);
    if (!m) return text;
    var labelText = m[1].replace(/^\s+|\s+$/g, ''), value = m[2];
    var words = seasonWords(), isSeason = false;
    for (var i = 0; i < words.length; i++) if (words[i].toLowerCase() === labelText.toLowerCase()) isSeason = true;
    if (!isSeason) return text;
    for (var j = 0; j < words.length; j++) {
      var re = new RegExp('(^|\\s)' + escapeRe(words[j]) + '(?=\\s|$)', 'ig');
      value = value.replace(re, ' ');
    }
    value = value.replace(/\s+/g, ' ').replace(/^\s+|\s+$/g, '');
    return value ? labelText + ': ' + value : text;
  }

  function patchFilter(inst) {
    if (!inst || inst.kmm_chosen_patched || typeof inst.chosen !== 'function' || typeof inst.render !== 'function') return inst;
    inst.kmm_chosen_patched = true;
    var origChosen = inst.chosen;
    inst.chosen = function (type, select) {
      var list = [];
      for (var i = 0; select && i < select.length; i++) list.push(cleanChoice(select[i]));
      try {
        var box = $(inst.render()).find('.filter--' + type + ' > div');
        if (box.length) {
          var text = list.join(', ');
          box.text(text).attr('data-kmm-base', text).toggleClass('hide', !list.length);
          return;
        }
      } catch (e) {}
      return origChosen.call(inst, type, list);
    };
    return inst;
  }

  (function wrapFilter() {
    var Orig = Lampa && Lampa.Filter;
    if (typeof Orig !== 'function' || Orig.kmm_wrapped) return;
    var Wrapped = function () {
      var args = [null];
      for (var i = 0; i < arguments.length; i++) args.push(arguments[i]);
      var inst = new (Function.prototype.bind.apply(Orig, args))();
      return patchFilter(inst);
    };
    Wrapped.prototype = Orig.prototype;
    for (var k in Orig) if (Object.prototype.hasOwnProperty.call(Orig, k)) Wrapped[k] = Orig[k];
    Wrapped.kmm_wrapped = true;
    Lampa.Filter = Wrapped;
  })();

  (function addStyle() {
    if (document.getElementById('kmm-update-style')) return;
    var css =
      '.simple-button--filter.filter--sort > div{max-width:none !important;overflow:visible !important;white-space:nowrap}' +
      '.simple-button--filter.filter--filter > div{max-width:22em !important;overflow:hidden;white-space:nowrap;-o-text-overflow:ellipsis;text-overflow:ellipsis}' +
      '.filter--kmm-update{-webkit-flex-shrink:0;-ms-flex-negative:0;flex-shrink:0;white-space:nowrap}' +
      '.filter--kmm-update .kmm-count{display:inline-block;min-width:2.6em;text-align:left;margin-left:0.3em}' +
      '.filter--kmm-update .kmm-count:empty{display:none}';
    var st = document.createElement('style');
    st.id = 'kmm-update-style';
    st.type = 'text/css';
    st.appendChild(document.createTextNode(css));
    (document.head || document.body).appendChild(st);
  })();

  function saveStat(cacheKey, data) {
    var old = window.kmm_uakino_stats[cacheKey];
    window.kmm_uakino_stats[cacheKey] = {
      count: data.count, index: data.index || 0, current: data.current || '',
      time: Date.now(), first_time: (old && old.first_time) ? old.first_time : Date.now()
    };
  }
 
  // «Оновити»: сервер перемикає картку на наступне джерело, потім перезапуск компонента.
  var refreshing = false;
  function forceRefresh() {
    var act = Lampa.Activity.active();
    if (!act || !act.activity || refreshing) return;
    var mData = getMovieData(act);
    var cacheKey = mData.id + '_' + mData.isTv;
    refreshing = true;
 
    function reload() {
      refreshing = false;
      var cur = Lampa.Activity.active();
      if (!cur || !cur.activity) return;
      $('.filter--kmm-update').remove();
      sanitizeActivity(cur);
      Lampa.Activity.replace();
    }
 
    if (!mData.id) { reload(); return; }
    $.ajax({
      url: HOST + '/lite/' + BALANCER + '/next?id=' + encodeURIComponent(mData.id) + '&serial=' + mData.isTv,
      type: 'GET', dataType: 'json', timeout: 4000,
      success: function (data) {
        if (data && typeof data.count !== 'undefined') {
          saveStat(cacheKey, data);
          console.log('[KMM] Наступне джерело: ' + (data.current || '?') + ' (' + data.index + '/' + data.count + ')');
        }
      },
      error: function () { console.log('[KMM] /next недоступний — оновіть модуль на сервері'); },
      complete: reload
    });
  }
 
  // Автоперемикання при порожній видачі (не більше count-1 спроб за 60 с)
  Lampa.Listener.follow('activity', function (e) {
    if (e.type !== 'start' || !e.object || typeof e.object.empty !== 'function') return;
    var comp = e.object;
    if (comp.kmm_empty_wrapped) return;
    comp.kmm_empty_wrapped = true;
    var origEmpty = comp.empty;
    comp.empty = function () {
      var act = Lampa.Activity.active();
      if (isUakinoActive(act)) {
        var mData = getMovieData(act);
        var cacheKey = mData.id + '_' + mData.isTv;
        var stat = window.kmm_uakino_stats[cacheKey];
        var auto = window.kmm_uakino_auto[cacheKey];
        if (!auto || Date.now() - auto.time > 60000) auto = window.kmm_uakino_auto[cacheKey] = { tries: 0, time: Date.now() };
        if (stat && stat.count > 1 && auto.tries < stat.count - 1) {
          auto.tries++; auto.time = Date.now();
          setTimeout(forceRefresh, 50);
          return;
        }
      }
      return origEmpty.apply(comp, arguments);
    };
  });
 
  function label(base, stat) {
    if (!stat || !(stat.count > 0)) return base;
    return base + ' (' + (stat.index > 0 ? stat.index + '/' : '') + stat.count + ')';
  }
 
  var prevPush = window.lampac_online_context_menu ? window.lampac_online_context_menu.push : null;
  var prevOnSelect = window.lampac_online_context_menu ? window.lampac_online_context_menu.onSelect : null;
  window.lampac_online_context_menu = {
    push: function (menu) {
      if (typeof prevPush === 'function') { try { prevPush.apply(this, arguments); } catch (e) {} }
      var act = Lampa.Activity.active();
      if (!isUakinoActive(act)) return;
      var mData = getMovieData(act);
      menu.push({ title: label('Оновити джерело', window.kmm_uakino_stats[mData.id + '_' + mData.isTv]), kmm_refresh: true });
    },
    onSelect: function (a) {
      if (a && a.kmm_refresh) { Lampa.Select.close(); setTimeout(forceRefresh, 50); return; }
      if (typeof prevOnSelect === 'function') { try { prevOnSelect.apply(this, arguments); } catch (e) {} }
    }
  };
 
  function triggerFetch(id, isTv, cacheKey) {
    if (!id) return;
    if (window.kmm_uakino_fetching[cacheKey] && (Date.now() - window.kmm_uakino_fetching[cacheKey] < 4000)) return;
    window.kmm_uakino_fetching[cacheKey] = Date.now();
    $.ajax({
      url: HOST + '/lite/' + BALANCER + '/count?id=' + encodeURIComponent(id) + '&serial=' + isTv,
      type: 'GET', dataType: 'json', timeout: 4000,
      success: function (data) { if (data && typeof data.count !== 'undefined') saveStat(cacheKey, data); }
    });
  }
 
  var SVG = '<svg viewBox="0 0 15 15" fill="none" xmlns="http://www.w3.org/2000/svg" style="width:1.3em;height:1.3em;margin-right:0.5em;"><path d="M8.5 0.5L6.5 2.5M6.5 2.5L8.5 4.5M6.5 2.5H9.5C11.1569 2.5 12.5 3.84315 12.5 5.5V10.5M2.5 4.5C3.60457 4.5 4.5 3.60457 4.5 2.5C4.5 1.39543 3.60457 0.5 2.5 0.5C1.39543 0.5 0.5 1.39543 0.5 2.5C0.5 3.60457 1.39543 4.5 2.5 4.5ZM2.5 4.5V9.5C2.5 11.1569 3.84315 12.5 5.5 12.5H8M6.5 14.5L8.5 12.5L6.5 10.5M12.5 10.5C11.3954 10.5 10.5 11.3954 10.5 12.5C10.5 13.6046 11.3954 14.5 12.5 14.5C13.6046 14.5 14.5 13.6046 14.5 12.5C14.5 11.3954 13.6046 10.5 12.5 10.5Z" stroke="currentColor"></path></svg>';
 
  setInterval(function () {
    var act = Lampa.Activity.active();
    if (!act || !act.activity || !act.activity.render) return;
    var render = act.activity.render();
    if (!render) return;
    render = $(render);
    var sortBtn = render.find('.filter--sort').first();
    if (!sortBtn.length) return;
    var torrentFilter = sortBtn.parent();
    var btn = torrentFilter.find('.filter--kmm-update');
    var sortBox = sortBtn.children('div').first();

    if (!isUakinoActive(act)) {
      if (btn.length) btn.remove();
      if (sortBox.attr('data-kmm-cur')) { sortBox.text(sortBox.attr('data-kmm-base') || sortBox.text()); sortBox.removeAttr('data-kmm-cur'); }
      return;
    }

    if (btn.length > 1) { btn.slice(1).remove(); btn = btn.first(); }
    if (!btn.length) {
      btn = $('<div class="simple-button simple-button--filter selector filter--kmm-update">' + SVG + '<span>Оновити<span class="kmm-count"></span></span></div>');
      btn.on('hover:enter click', function (e) { if (e && e.stopPropagation) e.stopPropagation(); forceRefresh(); });
      torrentFilter.append(btn);
      try {
        var enabled = Lampa.Controller.enabled();
        if (enabled && enabled.name === 'content') Lampa.Controller.collectionAppend(btn);
      } catch (e) {}
    } else if (!btn.is(torrentFilter.children().last())) {
      // Lampa могла дописати свої кнопки після нашої: повертаємо «Оновити» в кінець рядка, не створюючи наново.
      torrentFilter.append(btn);
    }

    var mData = getMovieData(act);
    if (!mData.id) return;
    var cacheKey = mData.id + '_' + mData.isTv;
    var stat = window.kmm_uakino_stats[cacheKey];
    if (stat) {
      var countEl = btn.find('.kmm-count'), count = label('', stat).replace(/^\s+/, '');
      if (countEl.text() !== count) countEl.text(count);

      // Назва джерела: «UAkinoTV · ASHDI» — видно, з якого балансера зараз видача.
      if (sortBox.length) {
        var base = sortBox.attr('data-kmm-base');
        if (!base) { base = sortBox.text().split(' · ')[0]; sortBox.attr('data-kmm-base', base); }
        var full = stat.current && base.toLowerCase().indexOf(String(stat.current).toLowerCase()) < 0 ? base + ' · ' + stat.current : base;
        if (sortBox.text() !== full) sortBox.text(full).attr('data-kmm-cur', stat.current || '');
      }

      if (Date.now() - stat.first_time < 25000 && Date.now() - stat.time > 4500) triggerFetch(mData.id, mData.isTv, cacheKey);
    } else {
      triggerFetch(mData.id, mData.isTv, cacheKey);
    }
  }, 500);
})();
 
