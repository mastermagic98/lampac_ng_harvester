namespace KMM.Harvester.Core
{
    /// <summary>
    /// Плагін Lampa «Nightingale»: прапор України на картках, для яких harvester має відео.
    /// Віддається за адресою /harvester/nightingale.js.
    /// Перероблено з Nightingale 0.0.1 (@lme_chat, github.com/lampame/main): замість стороннього WH API
    /// питає свій сервер, один запит на пачку карток. Пишеться на ES5 без Promise: старі телевізійні браузери.
    /// </summary>
    public static class NightingalePlugin
    {
        public const string Script = """
(function () {
  'use strict';
  if (window.kmm_nightingale_plugin) return;
  window.kmm_nightingale_plugin = true;
  // Оригінальний Nightingale, якщо він теж встановлений і завантажується пізніше, не запуститься.
  window.plugin_nightingale_ready = true;

  var HOST = '{localhost}';
  var CACHE_KEY = 'kmm_nightingale_cache_v1';
  var CACHE_SIZE = 3000;
  var HOUR = 1000 * 60 * 60;
  // 1 — відео є, 0 — шукали й не знайшли, -1 — harvester ще не шукав.
  var TTL = { '1': 24 * HOUR, '0': 6 * HOUR, '-1': HOUR };
  var BATCH_SIZE = 50;
  var BATCH_WAIT = 150;
  var TIMEOUT = 10000;
  var RETRY_AFTER = 60000;

  var manifest = {
    type: 'other',
    version: '1.0.0',
    author: '@lme_chat, KMM.Harvester',
    name: 'Nightingale (Harvester)',
    description: 'Прапор України на картках, для яких harvester має відео',
    component: 'kmm_nightingale'
  };

  var storage = {};
  var waiting = {};   // ключ → картки, що чекають на відповідь
  var queue = [];
  var batchTimer = null;
  var saveTimer = null;
  var pausedUntil = 0;

  function isFresh(node, now) {
    return !!node && !!TTL[node.v] && node.t <= now && node.t > now - TTL[node.v];
  }

  function loadCache() {
    var saved = Lampa.Storage.get(CACHE_KEY, {}) || {};
    var now = Date.now();
    for (var key in saved) {
      if (isFresh(saved[key], now)) storage[key] = saved[key];
    }
  }

  function saveCache() {
    clearTimeout(saveTimer);
    saveTimer = setTimeout(function () {
      var keys = Object.keys(storage);
      if (keys.length > CACHE_SIZE) {
        keys.sort(function (a, b) { return storage[a].t - storage[b].t; });
        keys = keys.slice(0, Math.ceil(keys.length * 0.4));
        for (var i = 0; i < keys.length; i++) delete storage[keys[i]];
      }
      Lampa.Storage.set(CACHE_KEY, storage);
    }, 400);
  }

  function mediaKey(data) {
    if (!data) return null;
    if (data.source && data.source !== 'tmdb' && data.source !== 'cub') return null;

    var id = parseInt(data.id, 10);
    if (!id || id <= 0) return null;

    var type = String(data.media_type || '').toLowerCase();
    // У персон TMDB теж є original_name, тож без цієї перевірки актор вважався б серіалом.
    if (type === 'person' || data.known_for_department || data.profile_path) return null;
    if (type !== 'tv' && type !== 'movie') {
      if (data.original_name || data.first_air_date || data.number_of_seasons) type = 'tv';
      else if (data.title || data.original_title || data.release_date) type = 'movie';
      else return null;
    }
    return type + '-' + id;
  }

  function renderFlag(card) {
    if (!card || typeof card.render !== 'function') return;
    var root = card.render(true);
    if (!root || !root.querySelector || root.querySelector('.nightingale-ua-flag')) return;
    var view = root.querySelector('.card__view');
    if (!view) return;
    var badge = document.createElement('div');
    badge.className = 'nightingale-ua-flag';
    var inner = document.createElement('span');
    inner.className = 'nightingale-ua-flag__inner';
    badge.appendChild(inner);
    view.appendChild(badge);
  }

  function sendBatch() {
    batchTimer = null;
    var keys = queue.splice(0, BATCH_SIZE);
    if (!keys.length) return;
    if (queue.length) scheduleBatch();

    Lampa.Network.silent(HOST + '/harvester/nightingale/flags?ids=' + keys.join(','), function (response) {
      var now = Date.now();
      for (var i = 0; i < keys.length; i++) {
        var key = keys[i];
        var cards = waiting[key] || [];
        delete waiting[key];
        var value = response ? response[key] : null;
        if (typeof value !== 'number' || !TTL[value]) continue;
        storage[key] = { v: value, t: now };
        if (value === 1) for (var j = 0; j < cards.length; j++) renderFlag(cards[j]);
      }
      saveCache();
    }, function () {
      // Збій мережі не означає «немає українською»: нічого не запам'ятовуємо, лише робимо паузу.
      for (var i = 0; i < keys.length; i++) delete waiting[keys[i]];
      pausedUntil = Date.now() + RETRY_AFTER;
    }, null, { timeout: TIMEOUT });
  }

  function scheduleBatch() {
    if (!batchTimer) batchTimer = setTimeout(sendBatch, BATCH_WAIT);
  }

  function onCardVisible(card) {
    var key = mediaKey(card && card.data);
    if (!key) return;

    var now = Date.now();
    if (isFresh(storage[key], now)) {
      if (storage[key].v === 1) renderFlag(card);
      return;
    }
    if (waiting[key]) {
      waiting[key].push(card);
      return;
    }
    if (now < pausedUntil) return;
    waiting[key] = [card];
    queue.push(key);
    scheduleBatch();
  }

  function patchCard() {
    var map = Lampa.Maker && Lampa.Maker.map ? Lampa.Maker.map('Card') : null;
    if (!map || !map.Card || typeof map.Card.onVisible !== 'function') {
      console.log('Nightingale', 'ця версія Lampa не підтримується: немає Lampa.Maker');
      return;
    }
    var original = map.Card.onVisible;
    map.Card.onVisible = function () {
      original.apply(this, arguments);
      try {
        onCardVisible(this);
      } catch (e) {
        console.log('Nightingale', 'error', e.message);
      }
    };
  }

  function addStyle() {
    var css = '.nightingale-ua-flag{position:absolute;top:.45em;right:.45em;width:2.1em;height:1.35em;-webkit-border-radius:.22em;border-radius:.22em;border:1px solid rgba(255,255,255,0.4);overflow:hidden;z-index:2;pointer-events:none;-webkit-box-shadow:0 .14em .45em rgba(0,0,0,0.42);box-shadow:0 .14em .45em rgba(0,0,0,0.42)}' +
      '.nightingale-ua-flag__inner{display:block;width:100%;height:100%;background:-webkit-linear-gradient(top,#0057b8 50%,#ffd700 50%);background:linear-gradient(180deg,#0057b8 50%,#ffd700 50%)}';
    var style = document.createElement('style');
    style.id = 'kmm-nightingale-style';
    style.appendChild(document.createTextNode(css));
    (document.head || document.body).appendChild(style);
  }

  function start() {
    Lampa.Manifest.plugins = manifest;
    loadCache();
    addStyle();
    patchCard();
  }

  if (window.appready) start();
  else {
    Lampa.Listener.follow('app', function (e) {
      if (e.type === 'ready') start();
    });
  }
})();
""";
    }
}
