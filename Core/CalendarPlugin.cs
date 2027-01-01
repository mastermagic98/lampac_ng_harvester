namespace KMM.Harvester.Core
{
    /// <summary>
    /// Плагін Lampa «Календар»: сітка днів як у стандартному «Розкладі», але з виходом усіх серіалів і фільмів,
    /// а не лише підписаних. Віддається за адресою /harvester/calendar.js. Пишеться на ES5: старі телевізійні браузери.
    /// </summary>
    public static class CalendarPlugin
    {
        public const string Script = """
(function () {
  'use strict';
  if (window.kmm_calendar_plugin) return;
  window.kmm_calendar_plugin = true;

  var API = '{localhost}/harvester/calendar/';
  var WEEK = ['Нд', 'Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб'];
  var ICON = '<svg viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg"><rect x="3" y="5" width="18" height="16" rx="2.5" stroke="currentColor" stroke-width="2.2"/><path d="M3 10H21M8 2.5V6.5M16 2.5V6.5" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"/><path d="M7.5 14H10M14 14H16.5M7.5 17.5H10" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"/></svg>';

  function esc(text) {
    return String(text || '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  function two(n) { return (n < 10 ? '0' : '') + n; }

  function today() {
    var d = new Date();
    return d.getFullYear() + '-' + two(d.getMonth() + 1) + '-' + two(d.getDate());
  }

  // '2027-01-05' → 05.01 та день тижня; new Date(рядок) дав би UTC і міг би зсунути день.
  function dayText(date) {
    var p = date.split('-');
    return { short: p[2] + '.' + p[1], week: WEEK[new Date(+p[0], +p[1] - 1, +p[2]).getDay()] };
  }

  function openCard(item) {
    var tv = item.type === 'tv';
    var card = { id: item.id, source: 'tmdb', poster_path: item.poster, vote_average: item.vote };
    card[tv ? 'name' : 'title'] = item.title;
    card[tv ? 'original_name' : 'original_title'] = item.original;
    card[tv ? 'first_air_date' : 'release_date'] = item.year || '';
    Lampa.Activity.push({ url: '', component: 'full', id: item.id, method: item.type, card: card, source: 'tmdb' });
  }

  function note(item) {
    if (item.type === 'movie') return item.world ? 'Фільм, світова прем\'єра' : 'Фільм, прем\'єра в Україні';
    if (item.from === 1) return item.s === 1 ? 'Новий серіал' : 'Прем\'єра сезону';
    return item.to > item.from ? 'Нові серії' : 'Нова серія';
  }

  function dayRow(item, date) {
    var row = Lampa.Template.get('notice_card', { time: date, title: esc(item.title), descr: esc(note(item)) + (item.name ? ': ' + esc(item.name) : '') });
    var foot = $('<div class="notice__footer"></div>');
    if (item.type === 'tv') {
      foot.append('<div>S - <b>' + item.s + '</b></div>');
      foot.append('<div>E - <b>' + item.from + (item.to > item.from ? '–' + item.to : '') + '</b></div>');
    }
    if (item.ua) foot.append('<div><b>' + (item.type === 'tv' ? 'Серіал є українською' : 'Є українською') + '</b></div>');
    if (foot.children().length) row.find('.notice__descr').append(foot);

    var img = row.find('img');
    if (item.poster) Lampa.Utils.imgLoad(img, Lampa.TMDB.image('t/p/w200' + item.poster), function () { row.addClass('image--loaded'); });
    else img.remove();

    row.on('hover:enter', function () {
      Lampa.Modal.close();
      openCard(item);
    });
    return row;
  }

  function Calendar() {
    var net = new Lampa.Reguest();
    var scroll = new Lampa.Scroll({ mask: true, over: true, step: 300 });
    var html = $('<div></div>');
    var body = $('<div class="timetable"></div>');
    var status = $('<div class="kmm-calendar__status"></div>');
    var self = this;
    var timer, last, destroyed;

    this.create = function () {
      scroll.minus();
      scroll.append(status);
      scroll.append(body);
      html.append(scroll.render());
      this.activity.loader(true);
      load();
      return this.render();
    };

    function load() {
      net.timeout(15000);
      net.silent(API + 'days?from=' + today(), function (json) {
        if (destroyed) return;
        if (json.days) {
          status.remove();
          json.days.forEach(append);
          ready();
        }
        else if (json.building) {
          // Перше збирання на сервері триває кілька хвилин.
          status.text('Календар збирається вперше' + (json.total ? ': ' + json.done + ' з ' + json.total : '') + '. Зачекайте кілька хвилин.');
          ready();
          timer = setTimeout(load, 3000);
        }
        else fail();
      }, fail);
    }

    function fail() {
      if (destroyed) return;
      status.text('Не вдалося завантажити календар. Спробуйте пізніше.');
      ready();
    }

    function ready() {
      self.activity.loader(false);
      // Поки відкрите меню або інший екран, фокус не забираємо.
      var name = Lampa.Controller.enabled().name;
      if (Lampa.Activity.active().activity === self.activity && name !== 'menu' && name !== 'modal') self.activity.toggle();
    }

    function append(day) {
      var text = dayText(day.date);
      var item = $('<div class="timetable__item selector"><div class="timetable__inner"><div class="timetable__date"></div><div class="timetable__body"></div></div></div>');
      item.find('.timetable__date').text(text.short + ' - ' + text.week + '.');
      day.top.forEach(function (title) {
        item.find('.timetable__body').append('<div><span style="background-color:' + Lampa.Utils.stringToHslColor(title, 50, 50) + '"></span>' + esc(title) + '</div>');
      });
      if (day.count > day.top.length) item.find('.timetable__body').append('<div>+' + (day.count - day.top.length) + '</div>');
      if (day.count) item.addClass('timetable__item--any');

      item.on('hover:focus', function () {
        last = item[0];
        scroll.update(item);
      }).on('hover:hover', function () {
        last = item[0];
        Navigator.focused(last);
      }).on('hover:enter', function () {
        last = item[0];
        if (day.count) openDay(day.date, text);
      });
      body.append(item);
    }

    function openDay(date, text) {
      net.timeout(15000);
      net.silent(API + 'day?date=' + date, function (json) {
        if (destroyed || !json.results.length) return;
        var list = $('<div></div>');
        json.results.forEach(function (item) { list.append(dayRow(item, text.short)); });
        Lampa.Modal.open({
          title: 'Виходить ' + text.short + ', ' + text.week,
          size: 'medium',
          html: list,
          onBack: function () {
            Lampa.Modal.close();
            Lampa.Controller.toggle('content');
          }
        });
      }, function () { Lampa.Noty.show('Не вдалося завантажити день'); });
    }

    this.start = function () {
      Lampa.Controller.add('content', {
        link: self,
        toggle: function () {
          Lampa.Controller.collectionSet(scroll.render());
          Lampa.Controller.collectionFocus(last || false, scroll.render());
        },
        left: function () {
          if (Navigator.canmove('left')) Navigator.move('left');
          else Lampa.Controller.toggle('menu');
        },
        right: function () { Navigator.move('right'); },
        up: function () {
          if (Navigator.canmove('up')) Navigator.move('up');
          else Lampa.Controller.toggle('head');
        },
        down: function () { if (Navigator.canmove('down')) Navigator.move('down'); },
        back: function () { Lampa.Activity.backward(); }
      });
      Lampa.Controller.toggle('content');
    };

    this.pause = function () {};
    this.stop = function () {};
    this.render = function () { return html; };
    this.destroy = function () {
      destroyed = true;
      clearTimeout(timer);
      net.clear();
      scroll.destroy();
      html.remove();
    };
  }

  function addMenu() {
    var button = Lampa.Menu.addButton(ICON, 'Календар', function () {
      Lampa.Activity.push({ url: '', title: 'Календар', component: 'kmm_calendar', page: 1 });
    });
    // Поруч зі стандартним «Розкладом», якщо він є в меню.
    var standard = $('.menu .menu__item[data-action="timetable"]');
    if (button && standard.length) standard.first().after(button);
  }

  function start() {
    Lampa.Manifest.plugins = {
      type: 'other',
      version: '1.0.0',
      author: 'KMM.Harvester',
      name: 'Календар (Harvester)',
      description: 'Вихід усіх серіалів і фільмів на 30 днів. Дані: TVmaze (CC BY-SA), TMDB',
      component: 'kmm_calendar'
    };
    $('head').append('<style>.kmm-calendar__status{font-size:1.4em;line-height:1.5;padding:0 1.5em 1em}.kmm-calendar__status:empty{display:none}</style>');
    Lampa.Component.add('kmm_calendar', Calendar);
    addMenu();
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
