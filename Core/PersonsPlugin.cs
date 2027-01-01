namespace KMM.Harvester.Core
{
    /// <summary>
    /// Плагін Lampa «Особи»: замінює вміст стандартного пункту меню «Особи» на пошук акторів,
    /// сторінку з біографією і фільмографію, де першим рядком іде те, що harvester має українською.
    /// Віддається за адресою /harvester/persons.js. Пишеться на ES5: старі телевізійні браузери.
    /// </summary>
    public static class PersonsPlugin
    {
        public const string Script = """
(function () {
  'use strict';
  if (window.kmm_persons_plugin) return;
  window.kmm_persons_plugin = true;

  var API = '{localhost}/harvester/persons/';
  var RECENT_KEY = 'kmm_persons_recent';
  var RECENT_SIZE = 20;
  var ICON = '<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><circle cx="10.5" cy="10.5" r="6.5" stroke="currentColor" stroke-width="2.4"/><path d="M15.5 15.5L21 21" stroke="currentColor" stroke-width="2.4" stroke-linecap="round"/></svg>';

  var ROWS = {
    ua: 'Є українською',
    movie: 'Фільми',
    tv: 'Серіали',
    crew: 'За кадром',
    show: 'Телешоу'
  };
  // Рядки, які головний екран довантажує під час прокручування.
  var NEXT = [
    { title: 'Українські актори й режисери', path: 'popular?ua=1&page=1' },
    { title: 'Ще популярні', path: 'popular?page=2' },
    { title: 'Ще українські', path: 'popular?ua=1&page=2' }
  ];
  var JOBS = {
    Acting: ['Актор', 'Акторка'],
    Directing: ['Режисер', 'Режисерка'],
    Writing: ['Сценарист', 'Сценаристка'],
    Production: ['Продюсер', 'Продюсерка'],
    Creator: ['Автор', 'Авторка']
  };

  function load(net, path, done, fail) {
    net.timeout(20000);
    net.silent(API + path, done, fail);
  }

  function esc(text) {
    return String(text || '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  function parseDate(text) {
    var m = /^(\d{4})-(\d\d)-(\d\d)$/.exec(text || '');
    return m ? { y: +m[1], m: +m[2], d: +m[3], text: m[3] + '.' + m[2] + '.' + m[1] } : null;
  }

  function years(n) {
    var d = n % 10, h = n % 100;
    if (d === 1 && h !== 11) return n + ' рік';
    if (d >= 2 && d <= 4 && (h < 12 || h > 14)) return n + ' роки';
    return n + ' років';
  }

  function lifeText(person) {
    var born = parseDate(person.birthday), died = parseDate(person.deathday);
    if (!born) return died ? 'Дата смерті: ' + died.text : '';
    var now = new Date();
    var end = died || { y: now.getFullYear(), m: now.getMonth() + 1, d: now.getDate() };
    var age = end.y - born.y - (end.m < born.m || (end.m === born.m && end.d < born.d) ? 1 : 0);
    return born.text + (died ? ' – ' + died.text : '') + ' (' + years(age) + ')';
  }

  function jobText(person) {
    var job = JOBS[person.known_for_department];
    return job ? job[person.gender === 1 ? 1 : 0] : '';
  }

  function recent() {
    var list = Lampa.Storage.get(RECENT_KEY, '[]');
    return Object.prototype.toString.call(list) === '[object Array]' ? list : [];
  }

  function remember(person) {
    var list = recent().filter(function (p) { return p.id !== person.id; });
    list.unshift({ id: person.id, name: person.name, profile_path: person.profile_path, gender: person.gender, known_for_department: person.known_for_department });
    Lampa.Storage.set(RECENT_KEY, list.slice(0, RECENT_SIZE));
  }

  function openPerson(person) {
    Lampa.Activity.push({ url: '', title: person.name, component: 'kmm_person', id: person.id, page: 1 });
  }

  function openSearch(value) {
    Lampa.Input.edit({ title: 'Ім\'я актора або режисера', value: value || '', free: true, nosave: true }, function (text) {
      Lampa.Controller.toggle('content');
      text = String(text || '').trim();
      if (text) Lampa.Activity.push({ url: '', title: 'Особи: ' + text, component: 'kmm_persons_search', query: text, page: 1 });
    });
  }

  function background(data) {
    Lampa.Background.change(Lampa.Utils.cardImgBackground(data));
  }

  function personCards(list) {
    return list.map(function (source) {
      var person = {};
      for (var key in source) person[key] = source[key];
      person.params = {
        module: Lampa.Maker.module('Card').only('Card', 'Release', 'Callback'),
        emit: {
          onEnter: function () { openPerson(source); },
          onFocus: function () { background(source); }
        }
      };
      return person;
    });
  }

  function workCards(list) {
    return list.map(function (work) {
      work.params = {
        emit: {
          onEnter: function () { Lampa.Router.call('full', work); },
          onFocus: function () { background(work); }
        }
      };
      return work;
    });
  }

  function line(title, results) {
    return { title: title, results: results, params: { module: Lampa.Maker.module('Line').toggle(Lampa.Maker.module('Line').MASK.base, 'More') } };
  }

  // Рядок із довільною розміткою замість карток, як шапка на стандартній сторінці актора.
  function block(html) {
    return {
      results: [],
      params: {
        module: Lampa.Maker.module('Line').only('Event'),
        emit: {
          onCreate: function () { this.scroll.append(html); },
          onDestroy: function () { html.remove(); }
        }
      }
    };
  }

  function button(text, icon, call) {
    var el = $('<div class="full-start__button selector kmm-persons__button">' + (icon || '') + '<span>' + esc(text) + '</span></div>');
    el.on('hover:enter', call);
    return el;
  }

  function searchBlock(value) {
    var html = $('<div class="kmm-persons__search"></div>');
    html.append(button(value ? 'Інше ім\'я' : 'Знайти актора', ICON, function () { openSearch(value); }));
    return html;
  }

  // Пункт меню «Особи»
  function Home(object) {
    var net = new Lampa.Reguest();
    var next = 0;
    var comp = Lampa.Maker.make('Main', object);
    comp.use({
      onCreate: function () {
        var self = this;
        function show(popular) {
          var lines = [block(searchBlock())];
          var seen = recent();
          if (seen.length) lines.push(line('Ви переглядали', personCards(seen)));
          if (popular && popular.results.length) lines.push(line('Популярні зараз', personCards(popular.results)));
          self.build(lines);
          if (!popular) Lampa.Noty.show('Не вдалося завантажити популярних акторів');
        }
        load(net, 'popular?page=1', show, function () { show(null); });
      },
      onNext: function (resolve, reject) {
        var self = this;
        var part = NEXT[next++];
        if (!part) return reject.call(self);
        load(net, part.path, function (json) {
          if (json.results.length) resolve.call(self, [line(part.title, personCards(json.results))]);
          else reject.call(self);
        }, function () { reject.call(self); });
      },
      onDestroy: function () { net.clear(); }
    });
    return comp;
  }

  // Результати пошуку
  function Search(object) {
    var net = new Lampa.Reguest();
    var comp = Lampa.Maker.make('Main', object);
    comp.use({
      onCreate: function () {
        var self = this;
        load(net, 'search?query=' + encodeURIComponent(object.query), function (json) {
          var lines = [block(searchBlock(object.query))];
          var photo = [], rest = [];
          json.results.forEach(function (p) { (p.profile_path ? photo : rest).push(p); });
          if (photo.length) lines.push(line('Знайдено: ' + object.query, personCards(photo)));
          if (rest.length) lines.push(line(photo.length ? 'Без фото' : 'Знайдено: ' + object.query, personCards(rest)));
          if (!json.results.length) lines.push(block($('<div class="kmm-persons__empty">За запитом «' + esc(object.query) + '» нікого не знайдено. Спробуйте прізвище або ім\'я латиницею.</div>')));
          self.build(lines);
        }, function () { self.empty(); });
      },
      onDestroy: function () { net.clear(); }
    });
    return comp;
  }

  function openAbout(person, awards) {
    var parts = [];
    if (person.biography) parts.push(esc(person.biography));
    if (person.biography_en) parts.push('<b>Біографія англійською</b><br>' + esc(person.biography_en));
    if (awards.length) parts.push('<b>Нагороди (' + awards.length + ')</b><br>' + awards.map(esc).join('<br>'));
    Lampa.Modal.open({
      title: esc(person.name),
      size: 'large',
      html: $('<div class="about"></div>').html(parts.join('<br><br>').replace(/\n/g, '<br>')),
      onBack: function () {
        Lampa.Modal.close();
        Lampa.Controller.toggle('content');
      }
    });
  }

  function header(person) {
    var facts = [jobText(person), lifeText(person), person.place_of_birth, (person.countries || []).join(', '), person.height ? person.height + ' см' : ''].filter(function (x) { return !!x; });
    var html = $('<div class="kmm-person">' +
      '<div class="kmm-person__photo"><img></div>' +
      '<div class="kmm-person__body">' +
      '<div class="kmm-person__name">' + esc(person.name) + '</div>' +
      '<div class="kmm-person__facts">' + facts.map(esc).join('<span>●</span>') + '</div>' +
      '<div class="kmm-person__bio"></div>' +
      '<div class="kmm-person__buttons"></div>' +
      '</div></div>');

    var img = html.find('img')[0];
    img.onerror = function () { img.onerror = null; img.src = './img/actor.svg'; };
    img.src = person.profile_path ? Lampa.TMDB.image('t/p/w500' + person.profile_path) : './img/actor.svg';

    var buttons = html.find('.kmm-person__buttons');
    var bio = person.biography || person.biography_en;
    var awards = person.awards || [];
    html.find('.kmm-person__bio').text(bio || 'Біографії поки немає.');
    if (bio || awards.length) {
      buttons.append(button(!awards.length ? 'Біографія' : bio ? 'Біографія й нагороди' : 'Нагороди', '', function () { openAbout(person, awards); }));
    }
    buttons.append(button('Інший актор', ICON, function () { openSearch(); }));
    return html;
  }

  // Сторінка особи
  function Person(object) {
    var net = new Lampa.Reguest();
    var comp = Lampa.Maker.make('Main', object);
    comp.use({
      onCreate: function () {
        var self = this;
        load(net, 'info?id=' + encodeURIComponent(object.id), function (json) {
          remember(json.person);
          var lines = [block(header(json.person))];
          json.rows.forEach(function (row) {
            lines.push(line(ROWS[row.type] + ' (' + row.results.length + ')', workCards(row.results)));
          });
          if (json.partners.length) lines.push(line('Часто працює з', personCards(json.partners)));
          self.build(lines);
        }, function () { self.empty(); });
      },
      onDestroy: function () { net.clear(); }
    });
    return comp;
  }

  function addStyle() {
    var css = '.kmm-persons__search{display:-webkit-box;display:-webkit-flex;display:flex;padding:.5em 0 0}' +
      '.kmm-persons__button{-webkit-align-items:center;align-items:center}.kmm-persons__button svg{width:1.5em;height:1.5em}.kmm-persons__button span{display:inline!important}' +
      '.kmm-persons__empty{font-size:1.3em;line-height:1.5;padding:.5em 0}' +
      '.kmm-person{display:-webkit-box;display:-webkit-flex;display:flex;width:100%;padding-bottom:1em}' +
      '.kmm-person__photo{width:15em;height:22em;-webkit-flex-shrink:0;flex-shrink:0;margin-right:2em;border-radius:1em;overflow:hidden;background:rgba(255,255,255,.08)}' +
      '.kmm-person__photo img{width:100%;height:100%;object-fit:cover}' +
      '.kmm-person__body{min-width:0;max-width:60em;-webkit-box-flex:1;-webkit-flex:1;flex:1}' +
      '.kmm-person__name{font-size:3em;font-weight:600;line-height:1.2;margin-bottom:.3em}' +
      '.kmm-person__facts{font-size:1.2em;line-height:1.5;opacity:.75;margin-bottom:.8em}.kmm-person__facts span{font-size:.5em;margin:0 1em;vertical-align:middle}' +
      '.kmm-person__bio{font-size:1.2em;line-height:1.5;max-height:9em;overflow:hidden;display:-webkit-box;-webkit-line-clamp:6;-webkit-box-orient:vertical;margin-bottom:1.2em}' +
      '.kmm-person__buttons{display:-webkit-box;display:-webkit-flex;display:flex}' +
      '@media screen and (max-width:580px){.kmm-person{display:block}.kmm-person__photo{width:9em;height:13em;margin-bottom:1em}.kmm-person__name{font-size:2em}.kmm-person__buttons{-webkit-flex-wrap:wrap;flex-wrap:wrap}}';
    var style = document.createElement('style');
    style.id = 'kmm-persons-style';
    style.appendChild(document.createTextNode(css));
    (document.head || document.body).appendChild(style);
  }

  function start() {
    if (!Lampa.Maker || !Lampa.Maker.make || !Lampa.Router) {
      console.log('Persons', 'ця версія Lampa не підтримується: немає Lampa.Maker');
      return;
    }
    Lampa.Manifest.plugins = {
      type: 'other',
      version: '1.0.0',
      author: 'KMM.Harvester',
      name: 'Особи (Harvester)',
      description: 'Пошук фільмів і серіалів за актором, біографія, позначка «Є українською»',
      component: 'kmm_persons'
    };
    addStyle();
    // Пункт меню лишається стандартним (місце, іконка, редактор меню), міняється лише його екран.
    Lampa.Component.add('myperson', Home);
    Lampa.Component.add('kmm_persons_search', Search);
    Lampa.Component.add('kmm_person', Person);
    // Актори зі сторінки фільму й загального пошуку теж відкривають нову сторінку.
    // В інших джерелах каталогу id не з TMDB, для них лишається стандартна.
    var standard = Lampa.Component.get('actor');
    Lampa.Component.add('actor', function (object) {
      var foreign = object.source && object.source !== 'tmdb' && object.source !== 'cub';
      return foreign && standard ? new standard(object) : Person(object);
    });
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
