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

  var TROPHY = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" xmlns="http://www.w3.org/2000/svg"><path d="M8 4.5h8v5a4 4 0 0 1-8 0Z"/><path d="M8 6.5H5.5A2.5 2.5 0 0 0 8.2 10M16 6.5h2.5a2.5 2.5 0 0 1-2.7 3.5"/><path d="M12 13.5v3.5M8.5 20.5h7l-.8-3.5H9.3Z"/></svg>';

  var ROWS = {
    ua: 'Є українською',
    movie: 'Фільми',
    tv: 'Серіали',
    crew: 'За кадром',
    show: 'Телешоу'
  };
  var FILTERS = [
    { key: '', title: 'Усі' },
    { key: 'actor', title: 'Актори' },
    { key: 'director', title: 'Режисери' },
    { key: 'female', title: 'Жінки' },
    { key: 'male', title: 'Чоловіки' },
    { key: 'ua', title: 'Українські' }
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

  function runSearch(text) {
    text = String(text || '').trim();
    if (!text) return;
    var next = { url: '', title: 'Особи: ' + text, component: 'kmm_persons_search', query: text, page: 1 };
    // Новий пошук зі сторінки результатів замінює її, щоб «назад» вело до списку людей.
    if (Lampa.Activity.active().component === 'kmm_persons_search') Lampa.Activity.replace(next, true);
    else Lampa.Activity.push(next);
  }

  function openSearch(value) {
    Lampa.Input.edit({ title: 'Ім\'я актора або режисера', value: value || '', free: true, nosave: true }, function (text) {
      Lampa.Controller.toggle('content');
      runSearch(text);
    });
  }

  // Поле вводу на сторінці. На телевізорі відкриває клавіатуру Lampa, на комп'ютері й телефоні текст вводиться просто в поле.
  function searchField(value) {
    var html = $('<div class="kmm-persons__field selector">' + ICON + '<input type="text" autocomplete="off" placeholder="Знайти актора чи режисера"></div>');
    var input = html.find('input');
    var direct = !Lampa.Platform.tv();
    input.val(value || '');
    if (!direct) input.attr('readonly', 'readonly').attr('tabindex', '-1');

    html.on('hover:enter', function () {
      if (direct) input.focus();
      else openSearch(input.val());
    });
    input.on('focus', function () { if (direct) Lampa.Keypad.disable(); });
    input.on('blur', function () { if (direct) Lampa.Keypad.enable(); });
    input.on('keydown', function (e) {
      if (e.keyCode === 13) {
        e.preventDefault();
        // Keypad вмикається після відпускання клавіші, інакше той самий Enter знову відкрив би поле.
        input.one('keyup', function () {
          input.blur();
          runSearch(input.val());
        });
      }
      else if (e.keyCode === 27 || e.keyCode === 40) input.one('keyup', function () { input.blur(); });
    });
    return html;
  }

  function background(data) {
    Lampa.Background.change(Lampa.Utils.cardImgBackground(data));
  }

  // Другий рядок картки замість року.
  function setNote(card, note) {
    var el = $(card.render(true)).find('.card__age');
    if (note) el.text(note).addClass('kmm-persons__note');
    else el.remove();
  }

  function personCards(list) {
    return list.map(function (source) {
      // Без id і name: сторонні плагіни бачать картку з name, вважають її серіалом із тим самим id
      // і малюють на фото актора номер сезону й серії.
      var person = {
        title: source.name,
        media_type: 'person',
        profile_path: source.profile_path,
        img: source.profile_path ? '' : './img/actor.svg'
      };
      person.params = {
        module: Lampa.Maker.module('Card').only('Card', 'Callback'),
        emit: {
          onCreate: function () { setNote(this, source.note); },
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
          onCreate: function () { if (work.note) setNote(this, work.note); },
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

  // Розкладає людей рядками по ширині екрана, щоб вийшла сітка, як на сайті.
  function grid(list) {
    var probe = $('<div class="card" style="position:absolute;visibility:hidden"></div>').appendTo('body');
    var style = window.getComputedStyle(probe[0]);
    var width = probe[0].getBoundingClientRect().width + (parseFloat(style.marginLeft) || 0) + (parseFloat(style.marginRight) || 0);
    probe.remove();
    var side = 3 * parseFloat(window.getComputedStyle(document.body).fontSize);
    var size = Math.max(2, Math.floor((window.innerWidth - side) / (width || 200)));
    var lines = [];
    for (var i = 0; i < list.length; i += size) lines.push(line('', personCards(list.slice(i, i + size))));
    return lines;
  }

  function filterBlock(active, title) {
    var html = $('<div class="kmm-persons__all"><div class="kmm-persons__subtitle">' + esc(title) + '</div><div class="kmm-persons__filters"></div></div>');
    FILTERS.forEach(function (filter) {
      var el = $('<div class="kmm-persons__filter selector">' + filter.title + '</div>');
      if (filter.key === active) el.addClass('kmm-persons__filter--active');
      el.on('hover:enter', function () {
        if (filter.key === active) return;
        var next = { url: '', title: 'Особи: ' + filter.title.toLowerCase(), component: 'kmm_persons_list', filter: filter.key, page: 1 };
        if (Lampa.Activity.active().component === 'kmm_persons_list') Lampa.Activity.replace(next, true);
        else Lampa.Activity.push(next);
      });
      html.find('.kmm-persons__filters').append(el);
    });
    return html;
  }

  function topBlock(total, value) {
    var html = $('<div class="kmm-persons__top"><div class="kmm-persons__title">Зірки кіно й серіалів' + (total ? '<span>' + esc(total) + '</span>' : '') + '</div></div>');
    html.append(searchField(value));
    return html;
  }

  // Сторінка, що довантажує сітку «Усі люди» під час прокручування.
  function listPage(object, filter, first) {
    var net = new Lampa.Reguest();
    var page = 0;
    var comp = Lampa.Maker.make('Main', object);
    comp.use({
      onCreate: function () { first.call(this, net, function (number) { page = number; }); },
      onNext: function (resolve, reject) {
        var self = this;
        page++;
        load(net, 'list?filter=' + filter + '&page=' + page, function (json) {
          if (json.results.length) resolve.call(self, grid(json.results));
          else reject.call(self);
        }, function () { reject.call(self); });
      },
      onDestroy: function () { net.clear(); }
    });
    return comp;
  }

  // Пункт меню «Особи»: поле пошуку, рядки як на getshows.io/persons, далі сітка всіх людей.
  function Home(object) {
    return listPage(object, '', function (net) {
      var self = this;
      function show(json) {
        var lines = [block(topBlock(json.total.replace(/(\d)(?=(\d{3})+$)/g, '$1 ')))];
        var seen = recent();
        json.rows.forEach(function (row) {
          lines.push(line(row.title, row.type === 'films' ? workCards(row.results) : personCards(row.results)));
        });
        if (seen.length) lines.splice(2, 0, line('Ви переглядали', personCards(seen)));
        lines.push(block(filterBlock('', 'Усі люди')));
        self.build(lines);
      }
      load(net, 'home', show, function () {
        show({ total: '', rows: [] });
        Lampa.Noty.show('Не вдалося завантажити список людей');
      });
    });
  }

  // «Усі люди» з фільтром
  function List(object) {
    var filter = object.filter || '';
    return listPage(object, filter, function (net, loaded) {
      var self = this;
      load(net, 'list?filter=' + filter + '&page=1', function (json) {
        loaded(1);
        self.build([block(topBlock('')), block(filterBlock(filter, 'Усі люди'))].concat(grid(json.results)));
      }, function () { self.empty(); });
    });
  }

  function workLines(json, prefix) {
    return json.rows.map(function (row) {
      return line(prefix + ROWS[row.type] + ' (' + row.results.length + ')', workCards(row.results));
    });
  }

  // Результати пошуку: люди, а під ними фільми й серіали першого знайденого.
  function Search(object) {
    var net = new Lampa.Reguest();
    var comp = Lampa.Maker.make('Main', object);
    comp.use({
      onCreate: function () {
        var self = this;
        load(net, 'search?query=' + encodeURIComponent(object.query), function (json) {
          var lines = [block(topBlock('', object.query))];
          var found = json.results;
          if (!found.length) {
            lines.push(block($('<div class="kmm-persons__empty">За запитом «' + esc(object.query) + '» нікого не знайдено. Спробуйте прізвище або ім\'я латиницею.</div>')));
            return self.build(lines);
          }
          lines.push(line('Знайдено людей: ' + found.length, personCards(found)));
          load(net, 'info?id=' + found[0].id, function (info) {
            self.build(lines.concat(workLines(info, found[0].name + ': ')));
          }, function () { self.build(lines); });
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
    var awards = person.prizes ? [] : person.awards || [];
    html.find('.kmm-person__bio').text(bio || 'Біографії поки немає.');
    if (bio || awards.length) {
      buttons.append(button(!awards.length ? 'Біографія' : bio ? 'Біографія й нагороди' : 'Нагороди', '', function () { openAbout(person, awards); }));
    }
    buttons.append(button('Інший актор', ICON, function () { openSearch(); }));
    return html;
  }

  function trophy(src) {
    var el = $('<div class="kmm-prize__statue">' + TROPHY + '</div>');
    if (src) {
      var img = new Image();
      img.onload = function () { el.empty().append(img); };
      img.src = src;
    }
    return el;
  }

  function prizeModal(title, body) {
    Lampa.Modal.open({
      title: esc(title),
      size: 'large',
      html: body,
      onBack: function () {
        Lampa.Modal.close();
        Lampa.Controller.toggle('content');
      }
    });
  }

  // Записи премії за роками: спершу перемоги, потім номінації.
  function openPrize(prize) {
    var body = $('<div class="kmm-prizes"></div>');
    var last = '';
    prize.entries.forEach(function (entry) {
      var group = (entry.year ? entry.year + ' · ' : '') + (entry.win ? 'Перемоги' : 'Номінації');
      if (group !== last) {
        body.append('<div class="kmm-prizes__group' + (entry.win ? ' kmm-prizes__group--win' : '') + '">' + esc(group) + '</div>');
        last = group;
      }
      var el = $('<div class="kmm-prizes__entry selector"><div class="kmm-prizes__poster"></div><div><div class="kmm-prizes__title">' + esc(entry.title) + '</div><div class="kmm-prizes__category">' + esc(entry.category) + '</div></div></div>');
      if (entry.poster_path) $('<img>').attr('src', Lampa.TMDB.image('t/p/w92' + entry.poster_path)).appendTo(el.find('.kmm-prizes__poster'));
      el.on('hover:enter', function () {
        if (!entry.id) return;
        Lampa.Modal.close();
        Lampa.Controller.toggle('content');
        var card = { id: entry.id, title: entry.title, poster_path: entry.poster_path, source: 'tmdb' };
        if (entry.tv) card.name = card.original_name = entry.title;
        Lampa.Router.call('full', card);
      });
      body.append(el);
    });
    prizeModal(prize.name + (prize.years ? ' · ' + prize.years : ''), body);
  }

  function openOther(list) {
    var body = $('<div class="kmm-prizes"></div>');
    list.forEach(function (item) {
      body.append('<div class="kmm-prizes__entry selector"><div><div class="kmm-prizes__title">' + esc(item.name) + '</div><div class="kmm-prizes__category">' + esc([item.category, item.years].filter(function (x) { return !!x; }).join(' · ')) + '</div></div></div>');
    });
    prizeModal('Інші відзнаки', body);
  }

  function prizesBlock(prizes) {
    var html = $('<div class="kmm-persons__all"><div class="kmm-persons__subtitle">Нагороди' + (prizes.summary ? '<span>' + esc(prizes.summary) + '</span>' : '') + '</div><div class="kmm-prize__row"></div></div>');
    var row = html.find('.kmm-prize__row');
    function tile(name, years, score, image, call) {
      var el = $('<div class="kmm-prize selector"><div><div class="kmm-prize__name">' + esc(name) + '</div><div class="kmm-prize__years">' + esc(years) + '</div><div class="kmm-prize__score">' + esc(score) + '</div></div></div>');
      el.prepend(trophy(image)).on('hover:enter', call);
      row.append(el);
    }
    prizes.list.forEach(function (prize) {
      tile(prize.name, prize.years, prize.score, prize.image, function () { openPrize(prize); });
    });
    if (prizes.other.length) tile('Інші відзнаки', 'за даними Wikidata', String(prizes.other.length), '', function () { openOther(prizes.other); });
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
          if (json.person.prizes) lines.push(block(prizesBlock(json.person.prizes)));
          lines = lines.concat(workLines(json, ''));
          if (json.partners.length) lines.push(line('Часто працює з', personCards(json.partners)));
          self.build(lines);
        }, function () { self.empty(); });
      },
      onDestroy: function () { net.clear(); }
    });
    return comp;
  }

  function addStyle() {
    var css = '.kmm-persons__top{width:100%}' +
      '.kmm-persons__title{font-size:2.4em;font-weight:600;line-height:1.2;margin-bottom:.5em}.kmm-persons__title span{font-size:.65em;font-weight:400;opacity:.6;margin-left:.6em}' +
      '.kmm-persons__field{display:-webkit-box;display:-webkit-flex;display:flex;-webkit-box-align:center;-webkit-align-items:center;align-items:center;width:100%;max-width:38em;padding:.8em 1.2em;border-radius:2em;background:rgba(255,255,255,.1);border:.15em solid rgba(255,255,255,.15);box-sizing:border-box}' +
      '.kmm-persons__field.focus,.kmm-persons__field.hover{border-color:#fff;background:rgba(255,255,255,.18)}' +
      '.kmm-persons__field svg{width:1.4em;height:1.4em;-webkit-flex-shrink:0;flex-shrink:0;margin-right:.8em;opacity:.7}' +
      '.kmm-persons__field input{-webkit-box-flex:1;-webkit-flex:1;flex:1;min-width:0;background:none;border:0;outline:0;padding:0;color:#fff;font-family:inherit;font-size:1.3em;line-height:1.4}' +
      '.kmm-persons__field input::-webkit-input-placeholder{color:rgba(255,255,255,.6)}' +
      '.kmm-persons__field input::placeholder{color:rgba(255,255,255,.6)}' +
      '.kmm-persons__field input[readonly]{pointer-events:none}' +
      '.kmm-persons__subtitle{font-size:1.6em;margin-bottom:.7em}' +
      '.kmm-persons__subtitle span{font-size:.75em;opacity:.65;margin-left:1em}' +
      '.kmm-prize__row{display:-webkit-box;display:-webkit-flex;display:flex;-webkit-flex-wrap:wrap;flex-wrap:wrap}' +
      '.kmm-prize{display:-webkit-box;display:-webkit-flex;display:flex;-webkit-box-align:center;-webkit-align-items:center;align-items:center;width:17em;padding:.8em 1em;margin:0 1em 1em 0;border-radius:1em;background:rgba(255,255,255,.08);box-sizing:border-box}' +
      '.kmm-prize.focus,.kmm-prizes__entry.focus{background:#fff;color:#000}' +
      '.kmm-prize__statue{width:3.2em;height:4.6em;-webkit-flex-shrink:0;flex-shrink:0;margin-right:1em;display:-webkit-box;display:-webkit-flex;display:flex;-webkit-box-align:center;-webkit-align-items:center;align-items:center;-webkit-box-pack:center;-webkit-justify-content:center;justify-content:center}' +
      '.kmm-prize__statue img{max-width:100%;max-height:100%}.kmm-prize__statue svg{width:2.6em;height:2.6em;color:#d9a520}' +
      '.kmm-prize__name{font-size:1.2em;font-weight:600;line-height:1.2}.kmm-prize__years{opacity:.65;margin:.2em 0}.kmm-prize__score{font-size:1.1em}' +
      '.kmm-prizes__group{font-size:1.2em;opacity:.7;margin:1em 0 .5em}.kmm-prizes__group--win{opacity:1;color:#d9a520}' +
      '.kmm-prizes__entry{display:-webkit-box;display:-webkit-flex;display:flex;-webkit-box-align:center;-webkit-align-items:center;align-items:center;padding:.6em .8em;border-radius:.7em}' +
      '.kmm-prizes__poster{width:3em;height:4.5em;-webkit-flex-shrink:0;flex-shrink:0;margin-right:1em;border-radius:.3em;overflow:hidden;background:rgba(127,127,127,.3)}.kmm-prizes__poster img{width:100%;height:100%;object-fit:cover}' +
      '.kmm-prizes__title{font-size:1.3em;line-height:1.3}.kmm-prizes__category{font-size:1.1em;line-height:1.3;opacity:.7}' +
      '.kmm-persons__filters{display:-webkit-box;display:-webkit-flex;display:flex;-webkit-flex-wrap:wrap;flex-wrap:wrap}' +
      '.kmm-persons__filter{font-size:1.2em;padding:.5em 1.1em;margin:0 .6em .5em 0;border-radius:2em;background:rgba(255,255,255,.1)}' +
      '.kmm-persons__filter--active{background:rgba(255,255,255,.3)}.kmm-persons__filter.focus{background:#fff;color:#000}' +
      '.kmm-persons__note{white-space:normal;overflow:hidden;max-height:2.6em;line-height:1.3}' +
      '.kmm-persons__empty{font-size:1.3em;line-height:1.5;padding:.5em 0}' +
      '.kmm-persons__button{-webkit-align-items:center;align-items:center}.kmm-persons__button svg{width:1.5em;height:1.5em}.kmm-persons__button span{display:inline!important}' +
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
    Lampa.Component.add('kmm_persons_list', List);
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
