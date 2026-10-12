"""Simple profile design mockups; no product code or project settings change."""
from pathlib import Path
from PIL import ImageDraw
from render_mockups import Canvas, C, font
ROOT=Path(__file__).resolve().parent

def button(s,x,y,w,label,accent=False):
    s.box(x,y,w,30,'gold' if accent else 'raised',r=5)
    s.text(x+10,y+5,label,15,'bg' if accent else 'text')
def field(s,x,y,w,label,value):
    s.text(x,y,label,14,'muted');s.box(x,y+21,w,29,'raised',r=5);s.text(x+9,y+26,value,15)
def render(kind,narrow=False):
    w,h=(1024,720) if narrow else (1280,800)
    s=Canvas();s.im=s.im.crop((0,0,w,h));s.d=ImageDraw.Draw(s.im)
    s.d.rectangle((0,0,w,28),fill='#eff7df');s.d.text((10,4),'v8-ci 0.1.14',font=font(14),fill='#10161e')
    nav=168; x=nav+16; right=w-32; fw=right-x; gap=16; half=(fw-gap)//2
    s.text(17,55,'v8-ci',24,bold=True)
    s.box(nav,40,w-nav-16,62);s.text(x,44,'Локальный репозиторий',14,'muted')
    s.text(x,71,r'F:\1C\Projects\RT_VT\sppr_gitflic',15);button(s,w-64,65,32,'…')
    for i,label in enumerate(['Запуск','Проект','Базы и профили','Конвейер','Тесты','Docker','Интеграции','История']):
        if i==2:s.box(8,119+i*35,148,30,'raised',r=5)
        s.text(17,125+i*35,label,15)
    s.box(nav,114,w-nav-16,h-174)
    s.text(x,126,'Базы и профили',22,bold=True)
    s.text(x,166,'Профиль',14,'muted');button(s,x+74,159,half-74,kind+'  ⌄')
    button(s,x+half+gap,159,110,'Действия ⌄');button(s,right-223,159,223,'Переменные и пароли…')
    s.text(x,209,'База',18,bold=True)
    field(s,x,238,half,'Тип','Серверная  ⌄' if kind=='server' else 'Файловая  ⌄')
    field(s,x+half+gap,238,half,'Исходная база','image:/opt/onec-ci/base-ib/base.dt' if kind=='server' else 'image:/opt/onec-ci/base-ib/1Cv8.1CD')
    s.text(x,307,'Подключение',18,bold=True)
    if kind=='server':
        field(s,x,336,half,'Сервер 1С','srv-1c:1541');field(s,x+half+gap,336,half,'СУБД','PostgreSQL  ⌄')
        field(s,x,388 if narrow else 394,half,'Пользователь 1С','Администратор');field(s,x+half+gap,388 if narrow else 394,half,'Сервер СУБД','srv-db:5432')
        field(s,x,440 if narrow else 452,half,'Пароль 1С','••••••••');field(s,x+half+gap,440 if narrow else 452,half,'Пользователь СУБД','ci_user')
        field(s,x+half+gap,492 if narrow else 510,half,'Пароль СУБД','••••••••')
        y=550 if narrow else 581
    else:
        field(s,x,336,half,'Пользователь 1С','Администратор');field(s,x+half+gap,336,half,'Пароль 1С','Не задан')
        y=416
    s.text(x,y,'Выполнение',18,bold=True)
    button(s,x,y+30,half,'Docker  ⌄');button(s,x+half+gap,y+30,half,'Настройки Docker →')
    button(s,x,y+72,fw,'›  Дополнительно')
    s.text(x,h-34,'Изменения сохранены',15,'muted');button(s,w-170,h-44,154,'Сохранить')
    s.d.rectangle((w-165,h-40,w-22,h-19),fill=C['raised']);s.text(w-157,h-39,'Сохранить',15,'faint')
    s.im.save(ROOT/f'images/2026-10-07-profiles-simple-{kind}{"-narrow" if narrow else ""}.png')
render('server');render('file');render('server',True)
