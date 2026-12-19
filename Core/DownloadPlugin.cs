namespace KMM.Harvester.Core
{
    /// <summary>
    /// Плагін Lampa «Завантажити на пристрій». Віддається за адресою /harvester/download.js.
    /// Пишеться на ES5: старі телевізійні браузери не розуміють нового синтаксису.
    /// Вбудовується в контекстне меню онлайн-плагіна Lampac через window.lampac_online_context_menu,
    /// не ламаючи інших плагінів, які вже використовують цей хук.
    /// </summary>
    public static class DownloadPlugin
    {
        public const string Script = """
(function () {
  'use strict';
  if (window.kmm_download_plugin) return;
  window.kmm_download_plugin = true;

  var HOST = '{localhost}';
  var QUALITIES = [1080, 720];

  function pad(n) {
    n = parseInt(n, 10) || 0;
    return n < 10 ? '0' + n : '' + n;
  }

  function heightOf(label) {
    var s = String(label || '');
    var m = s.match(/(\d{3,4})p/i);
    if (m) return parseInt(m[1], 10);
    if (/4k|uhd/i.test(s)) return 2160;
    if (/fhd/i.test(s)) return 1080;
    if (/\bhd\b/i.test(s)) return 720;
    return 0;
  }

  function cleanUrl(u) {
    u = String(u || '');
    if (u.indexOf(' or ') !== -1) u = u.split(' or ')[0];
    return u;
  }

  // З кількох якостей балансера беремо найвищу, що не перевищує бажану; якщо якість одна (master-плейлист), її підбере сервер.
  function pickUrl(extra, q) {
    var best = null, bestH = -1, first = null, k, u, h;
    if (extra.quality) {
      for (k in extra.quality) {
        u = extra.quality[k];
        if (typeof u !== 'string' || !u) continue;
        if (!first) first = u;
        h = heightOf(k);
        if (h && h <= q && h > bestH) {
          best = u;
          bestH = h;
        }
      }
    }
    return cleanUrl(best || extra.file || first);
  }

  function hostOf(u) {
    var m = String(u || '').match(/^(?:https?:)?\/\/([^\/?#:]+)/i);
    return m ? m[1].toLowerCase() : '';
  }

  function fileName(params) {
    var act = Lampa.Activity.active();
    var card = (act && act.movie) || {};
    var name = card.title || card.name || card.original_title || card.original_name || 'video';
    var el = (params && params.element) || {};
    if (el.episode || el.season) {
      name += ' ' + (el.season ? 'S' + pad(el.season) : '') + (el.episode ? 'E' + pad(el.episode) : '');
    } else {
      var year = String(card.release_date || card.first_air_date || '').slice(0, 4);
      if (year) name += ' (' + year + ')';
    }
    var voice = el.voice_name || el.translate_voice || '';
    if (voice && typeof voice === 'string') name += ' - ' + voice;
    return name;
  }

  function downloadUrl(src, q, name) {
    return HOST + '/harvester/download?u=' + encodeURIComponent(src) + '&q=' + q + '&name=' + encodeURIComponent(name);
  }

  function isTv() {
    return Lampa.Platform.is('webos') || Lampa.Platform.is('tizen') || Lampa.Platform.is('orsay') || Lampa.Platform.is('netcast');
  }

  function openDownload(url, page) {
    try {
      if (typeof Android !== 'undefined' && Android.openBrowser) {
        Android.openBrowser(url);
        return true;
      }
    } catch (e) {}
    try {
      if (typeof nw !== 'undefined' && nw.Shell && nw.Shell.openExternal) {
        nw.Shell.openExternal(url);
        return true;
      }
    } catch (e) {}
    if (isTv()) return false;
    try {
      var a = document.createElement('a');
      a.href = url;
      if (!page) a.setAttribute('download', '');
      a.target = '_blank';
      a.rel = 'noopener';
      document.body.appendChild(a);
      a.click();
      setTimeout(function () {
        if (a.parentNode) a.parentNode.removeChild(a);
      }, 1000);
      return true;
    } catch (e) {}
    try {
      return !!window.open(url, '_blank');
    } catch (e) {}
    return false;
  }

  function copy(url) {
    Lampa.Utils.copyTextToClipboard(
      url,
      function () {
        Lampa.Noty.show('Посилання скопійовано. Відкрийте його в браузері телефону чи комп\'ютера, щоб завантажити файл.');
      },
      function () {
        Lampa.Noty.show('Не вдалося скопіювати посилання');
      }
    );
  }

  function showMenu(extra, params) {
    var enabled = Lampa.Controller.enabled().name;
    var name = fileName(params);
    var items = [];
    var tv = isTv();
    var i, q, src;

    src = pickUrl(extra, QUALITIES[0]);
    if (!src) {
      Lampa.Noty.show('Немає посилання на відео');
      return;
    }
    if (hostOf(src) && hostOf(src) !== hostOf(HOST)) {
      Lampa.Noty.show('Цей балансер віддає відео напряму, завантажити його через сервер не вийде');
      return;
    }

    for (i = 0; i < QUALITIES.length; i++) {
      q = QUALITIES[i];
      if (!tv) items.push({ title: 'Завантажити ' + q + 'p', subtitle: name, kmm_q: q, kmm_act: 'download' });
    }
    for (i = 0; i < QUALITIES.length; i++) {
      q = QUALITIES[i];
      items.push({ title: 'Скопіювати посилання ' + q + 'p', subtitle: 'Для завантаження в браузері або менеджері завантажень', kmm_q: q, kmm_act: 'copy' });
    }

    Lampa.Select.show({
      title: 'Завантажити на пристрій',
      items: items,
      onBack: function () {
        Lampa.Controller.toggle(enabled);
      },
      onSelect: function (a) {
        Lampa.Controller.toggle(enabled);
        var url = downloadUrl(pickUrl(extra, a.kmm_q), a.kmm_q, name);
        if (a.kmm_act === 'copy') return copy(url);
        if (openDownload(url))
          Lampa.Noty.show('Завантаження ' + a.kmm_q + 'p почалося. Файл з\'явиться в «Завантаженнях» пристрою.');
        else copy(url);
      }
    });
  }

  function showName() {
    var act = Lampa.Activity.active();
    var card = (act && act.movie) || {};
    return card.name || card.title || card.original_name || card.original_title || 'Серіал';
  }

  // «Завантажити сезон»: сторінка зі списком серій (зручно на телефоні) або весь сезон одним ZIP (зручно на комп'ютері).
  function showSeasonMenu(params) {
    var enabled = Lampa.Controller.enabled().name;
    var el = params.element;
    var base = HOST + '/harvester/download/season?src=' + encodeURIComponent(el.kmm_season) + '&name=' + encodeURIComponent(showName());
    var tv = isTv();
    var items = [];
    if (!tv) {
      items.push({ title: 'Список серій для завантаження', subtitle: 'Сторінка в браузері: кожна серія окремим файлом 1080p або 720p', kmm_url: base + '&mode=page', kmm_page: true });
      items.push({ title: 'Весь сезон одним ZIP, 1080p', subtitle: 'Серії по черзі в одному архіві; зручно на комп\'ютері', kmm_url: base + '&mode=zip&q=1080' });
      items.push({ title: 'Весь сезон одним ZIP, 720p', subtitle: 'Менший розмір', kmm_url: base + '&mode=zip&q=720' });
    }
    items.push({ title: 'Скопіювати посилання на список серій', subtitle: 'Відкрийте його в браузері телефону чи комп\'ютера', kmm_url: base + '&mode=page', kmm_copy: true });

    Lampa.Select.show({
      title: 'Завантажити сезон' + (el.season ? ' ' + el.season : ''),
      items: items,
      onBack: function () {
        Lampa.Controller.toggle(enabled);
      },
      onSelect: function (a) {
        Lampa.Controller.toggle(enabled);
        if (a.kmm_copy) return copy(a.kmm_url);
        if (openDownload(a.kmm_url, a.kmm_page)) {
          if (!a.kmm_page) Lampa.Noty.show('Завантаження сезону почалося. Серії записуються в архів по черзі, це надовго.');
        } else copy(a.kmm_url);
      }
    });
  }

  var other = window.lampac_online_context_menu;
  var mine = {
    push: function (menu, extra, params) {
      if (other && other.push) {
        try {
          other.push(menu, extra, params);
        } catch (e) {}
      }
      if (extra && (extra.file || extra.quality)) {
        menu.push({ title: 'Завантажити на пристрій', kmm_download: true, kmm_extra: extra });
      }
      if (params && params.element && params.element.kmm_season) {
        menu.push({ title: 'Завантажити сезон', kmm_season: true });
      }
    },
    onSelect: function (a, params) {
      if (other && other.onSelect) {
        try {
          other.onSelect(a, params);
        } catch (e) {}
      }
      if (a && a.kmm_season) {
        setTimeout(function () {
          showSeasonMenu(params);
        }, 50);
      }
      if (a && a.kmm_download) {
        // Онлайн-плагін після цього повертає фокус на список, тож меню показуємо трохи пізніше.
        setTimeout(function () {
          showMenu(a.kmm_extra, params);
        }, 50);
      }
    }
  };

  // Інший плагін (або lampainit-invc.js) може записати свій хук пізніше: зберігаємо його і викликаємо разом із нашим.
  try {
    Object.defineProperty(window, 'lampac_online_context_menu', {
      configurable: true,
      get: function () {
        return mine;
      },
      set: function (v) {
        if (v !== mine) other = v;
      }
    });
  } catch (e) {
    window.lampac_online_context_menu = mine;
  }
})();
""";
    }
}
