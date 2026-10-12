"""Design-only profiles screens, based on current v8ci.yaml fields."""
from pathlib import Path
from render_mockups import Canvas, C, font
from PIL import ImageDraw
ROOT=Path(__file__).resolve().parent

def button(s,x,y,w,label,active=False):
    s.box(x,y,w,30,'raised',edge='gold' if active else 'border',r=5);s.text(x+10,y+5,label,15,'gold' if active else 'text')
def row(s,x,y,w,label,value):
    s.text(x,y,label,15,'muted');s.box(x,y+22,w,30,'raised',r=5);s.text(x+9,y+27,value,16)
def frame(narrow=False,selected='server'):
    w,h=(1024,720) if narrow else (1600,900)
    s=Canvas();s.im=s.im.crop((0,0,w,h));s.d=ImageDraw.Draw(s.im)
    s.d.rectangle((0,0,w,28),fill='#eff7df');s.d.text((10,4),'v8-ci 0.1.14',font=font(14),fill='#10161e')
    nav=168 if narrow else 200
    s.text(18,58,'v8-ci',24,bold=True);s.box(nav,40,w-nav-16,64)
    s.text(nav+12,44,'Локальный репозиторий',14,'muted');s.text(nav+12,72,r'F:\1C\Projects\RT_VT\sppr_gitflic',15)
    button(s,w-56,66,32,'…')
    for i,label in enumerate(['Запуск','Проект','Базы и профили','Конвейер','Тесты','Docker','Интеграции','История']):
        if i==2:s.box(8,120+i*35,nav-20,30,'raised',r=4)
        s.text(17,125+i*35,label,15)
    s.box(nav,116,w-nav-16,h-176)
    s.text(nav+16,128,'Базы и профили',22,bold=True)
    button(s,w-252,126,218,'Переменные и пароли…')
    if not narrow:
        s.box(220,178,232,610,'bg',r=6)
        button(s,232,190,208,'Общие настройки')
        s.text(234,240,'Профили',15,'muted')
        for y,name,desc in [(270,'file','Файловая база'),(340,'server','Серверная база')]:
            s.box(232,y,208,58,'raised' if name==selected else 'bg',edge='gold' if name==selected else 'border',r=5)
            s.text(244,y+8,name,17,bold=True);s.text(244,y+34,desc,14,'muted')
        button(s,232,420,208,'+ Добавить профиль')
        button(s,232,460,208,'Копировать выбранный')
    s.text(nav+16,h-34,'Изменения сохранены',15,'muted');button(s,w-166,h-44,150,'Сохранить');s.d.rectangle((w-160,h-40,w-24,h-18),fill=C['raised']);s.text(w-152,h-39,'Сохранить',15,'faint')
    return s

s=frame(selected='server')
s.text(476,182,'server',22,bold=True);button(s,1440,180,110,'Действия ⌄')
s.text(476,214,'Задано для профиля · v8ci.yaml · Docker',14,'muted')
button(s,476,242,100,'База',True);button(s,586,242,210,'Среда выполнения');button(s,1240,242,310,'Использовать общие')
row(s,476,290,520,'Тип базы','Серверная  ⌄');row(s,1016,290,534,'Сервер 1С','${SERVER_1C}')
row(s,476,354,520,'Пользователь 1С','${SERVER_USER_1C}');row(s,1016,354,534,'Пароль 1С · переменная','${SERVER_PASSWORD_1C}')
row(s,476,418,520,'СУБД','PostgreSQL  ⌄');row(s,1016,418,534,'Сервер СУБД','${SERVER_PG}')
row(s,476,482,520,'Пользователь СУБД','${SERVER_USER_PG}');row(s,1016,482,534,'Пароль СУБД · переменная','${SERVER_PASSWORD_PG}')
row(s,476,546,1074,'Исходная база (seed)','image:/opt/onec-ci/base-ib/base.dt')
s.text(476,614,'Назначения баз',18,bold=True)
for x,label,value in [(476,'Подготовка','ci_prepare'),(840,'YAxUnit','ci_yaxunit'),(1204,'Vanessa','ci_va')]:row(s,x,642,346,label,value)
button(s,476,714,1074,'›  Кластер 1С и блокировки')
s.im.save(ROOT/'images/2026-10-07-profiles-server.png')

s=frame(selected='file')
s.text(476,182,'file',22,bold=True);button(s,1440,180,110,'Действия ⌄');s.text(476,214,'Задано для профиля · v8ci.yaml · Docker',14,'muted')
button(s,476,242,100,'База',True);button(s,586,242,210,'Среда выполнения');button(s,1240,242,310,'Использовать общие')
row(s,476,290,1074,'Тип базы','Файловая  ⌄')
row(s,476,354,1074,'Исходная база (seed)','image:/opt/onec-ci/base-ib/1Cv8.1CD')
row(s,476,418,520,'Пользователь 1С','Администратор');row(s,1016,418,534,'Пароль 1С','Не задан  ⌄')
s.im.save(ROOT/'images/2026-10-07-profiles-file.png')

s=frame(narrow=True)
button(s,184,170,390,'Профиль: server  ⌄');button(s,584,170,220,'Общие настройки');button(s,814,170,178,'Действия ⌄')
button(s,184,212,100,'База',True);button(s,294,212,210,'Среда выполнения')
for y,label,value in [(258,'Тип базы','Серверная  ⌄'),(321,'Сервер 1С','${SERVER_1C}'),(384,'Пользователь 1С','${SERVER_USER_1C}'),(447,'Пароль 1С · переменная','${SERVER_PASSWORD_1C}'),(510,'СУБД','PostgreSQL  ⌄'),(573,'Сервер СУБД','${SERVER_PG}')]:row(s,184,y,798,label,value)
s.box(998,258,5,366,'border',edge=None,r=2);s.box(998,258,5,165,'faint',edge=None,r=2)
s.im.save(ROOT/'images/2026-10-07-profiles-narrow.png')

# Object inheritance: no individual-field merging.
s=frame(selected='file')
s.text(476,182,'file',22,bold=True);button(s,1440,180,110,'Действия ⌄')
button(s,476,242,100,'База',True);button(s,586,242,210,'Среда выполнения');button(s,1240,242,310,'Использовать общие')
s.d.rectangle((1235,237,1560,278),fill=C['panel'])
s.text(476,291,'Из общих настроек',18,'muted');button(s,1240,284,310,'Задать для профиля')
row(s,476,342,1074,'Тип базы','Файловая')
row(s,476,406,1074,'Исходная база (seed)','image:/opt/onec-ci/base-ib/1Cv8.1CD')
row(s,476,470,520,'Пользователь 1С','Администратор');row(s,1016,470,534,'Пароль 1С · переменная','${FILE_PASSWORD_1C}')
# Muted values indicate read-only effective object.
for x,y,w,value in [(476,342,1074,'Файловая'),(476,406,1074,'image:/opt/onec-ci/base-ib/1Cv8.1CD'),(476,470,520,'Администратор'),(1016,470,534,'${FILE_PASSWORD_1C}')]:
    s.d.rectangle((x+5,y+26,x+w-5,y+48),fill=C['raised']);s.text(x+9,y+27,value,16,'faint')
s.im.save(ROOT/'images/2026-10-07-profiles-inherited.png')

s=frame(selected='server')
s.text(476,182,'server',22,bold=True);button(s,1440,180,110,'Действия ⌄')
button(s,476,242,100,'База');button(s,586,242,210,'Среда выполнения',True)
s.text(476,291,'Задано для профиля',16,'muted');button(s,1260,284,290,'Использовать общие')
row(s,476,342,1074,'Выполнение','Docker  ⌄')
row(s,476,406,1074,'Передаваемые переменные','ONEC_HASP_SERVER')
s.text(476,488,'Образ',15,'muted');s.text(476,514,'${CI_IMAGE}',17)
button(s,476,558,310,'Настройки Docker · server →')
s.im.save(ROOT/'images/2026-10-07-profiles-executor.png')

# Narrow lower-scroll position with actionable validation.
s=frame(narrow=True)
button(s,184,170,390,'Профиль: server  ⌄');button(s,584,170,220,'Общие настройки');button(s,814,170,178,'Действия ⌄')
button(s,184,212,100,'База',True);button(s,294,212,210,'Среда выполнения')
row(s,184,258,798,'Исходная база (seed)','image:/opt/onec-ci/base-ib/base.dt')
s.text(184,325,'Назначения баз',18,bold=True)
row(s,184,358,798,'Подготовка','ci_prepare');row(s,184,421,798,'YAxUnit','')
s.text(184,477,'Укажите базу YAxUnit',15,'red')
row(s,184,510,798,'Vanessa','ci_va')
button(s,184,588,798,'›  Кластер 1С и блокировки · 1 ошибка')
s.box(998,258,5,366,'border',edge=None,r=2);s.box(998,450,5,165,'faint',edge=None,r=2)
s.d.rectangle((180,675,830,715),fill=C['bg']);s.text(184,685,'1 файл изменён · 2 ошибки · Перейти к ошибке',15,'red')
s.im.save(ROOT/'images/2026-10-07-profiles-narrow-errors.png')

# Cross-section validation: seed from image cannot be used by local executor.
s=frame(selected='server')
s.text(476,182,'server',22,bold=True);button(s,1440,180,110,'Действия ⌄')
s.text(476,214,'Задано для профиля · v8ci.yaml · Local',14,'muted')
button(s,476,242,100,'База',True);button(s,586,242,210,'Среда выполнения');button(s,1240,242,310,'Использовать общие')
row(s,476,290,1074,'Тип базы','Серверная  ⌄')
row(s,476,354,1074,'Исходная база (seed)','image:/opt/onec-ci/base-ib/base.dt')
s.text(476,416,'Источник image: требует выполнения в Docker',16,'red')
button(s,476,452,310,'Изменить среду выполнения →')
button(s,476,528,1074,'›  Кластер 1С и блокировки · 1 ошибка')
s.text(476,579,'Не задан каталог блокировок · Перейти к полю →',16,'red')
s.d.rectangle((210,849,1400,891),fill=C['bg']);s.text(216,867,'1 файл изменён · 2 ошибки · Перейти к ошибке',15,'red')
s.im.save(ROOT/'images/2026-10-07-profiles-compatibility.png')
