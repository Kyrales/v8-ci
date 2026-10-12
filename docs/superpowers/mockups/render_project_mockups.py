"""Design-only Project tab mockups; does not change the application."""
from pathlib import Path
from render_mockups import Canvas, C, font
ROOT = Path(__file__).resolve().parent

def base(active):
    s = Canvas()
    s.im = s.im.crop((0,0,1600,900)); s.d = __import__('PIL.ImageDraw',fromlist=['Draw']).Draw(s.im)
    s.d.rectangle((0,0,1600,30),fill='#eff7df'); s.d.text((14,5),'v8-ci 0.1.14',font=font(14),fill='#10161e')
    s.text(22,65,'v8-ci',26,bold=True)
    s.box(200,44,1374,70)
    s.text(214,50,'Локальный репозиторий',15,'muted')
    s.box(214,76,1276,28,'raised',r=5);s.text(225,78,r'F:\1C\Projects\RT_VT\sppr_gitflic',16)
    s.box(1500,76,42,28,'raised',r=5);s.text(1510,78,'…',16)
    for i,label in enumerate(['Запуск','Проект','Базы и профили','Конвейер','Тесты','Docker','Интеграции','История']):
        if i==1:s.box(12,142+i*38,171,32,'raised',r=5)
        s.text(24,148+i*38,label,17)
    s.box(200,126,1374,704)
    s.text(220,143,'Проект',24,bold=True)
    s.box(1190,140,360,32,'raised',r=5);s.text(1203,144,'Копировать из другого проекта…',17)
    if active == 'Файлы YAML':
        s.d.rectangle((211,135,800,229),fill=C['panel'])
        s.text(220,143,'Редактор YAML',24,bold=True)
        s.text(220,195,'Файлы runner',17,'muted')
        s.d.rectangle((1180,135,1560,178),fill=C['panel'])
    else:
        s.box(220,188,252,36,'raised',r=5);s.text(232,194,'Редактировать YAML…',17)
    s.text(220,846,'Изменения сохранены',16,'muted');s.box(1420,844,154,36,'raised',r=5);s.text(1440,851,'Сохранить',17,'faint',True)
    return s

def field(s,x,y,label,value,w=570,select=False):
    s.text(x,y,label,16,'muted');s.box(x,y+24,w,34,'raised',r=5);s.text(x+10,y+30,value,17)
    if select:s.text(x+w-22,y+29,'⌄',17,'gold')

s=base('Настройки CI')
s.text(220,238,'v8ci.yaml',17,bold=True);s.text(338,239,'Схема 2',15,'muted')
s.box(1260,234,140,30,'raised',r=5);s.text(1273,239,'Выбрать файл',16)
s.box(1410,234,140,30,'raised',r=5);s.text(1425,239,'Редактор YAML',16)
s.text(220,270,r'F:\1C\Projects\RT_VT\sppr_gitflic\v8ci.yaml',15,'muted')
field(s,220,311,'Pipeline по умолчанию','ci-develop',645,True)
field(s,885,311,'Профиль по умолчанию','file',665,True)
s.text(220,389,'Очистка после сборки',18,bold=True)
s.box(220,424,20,20,'raised',r=3);s.text(222,421,'✓',18,'gold');s.text(252,422,'Включена',17)
field(s,885,389,'Таймаут очистки','10m',665)
s.box(220,485,1330,44,'raised',r=6);s.text(233,495,'›  Подготовка базы',18)
s.box(220,541,1330,44,'raised',r=6);s.text(233,551,'›  Общая среда выполнения',18)
s.box(220,597,1330,44,'raised',r=6);s.text(233,607,'›  Доступы и политика хоста',18)
s.im.save(ROOT/'images/2026-10-07-project-ci.png')

s=base('Файлы YAML')
s.text(220,242,'Файл',16,'muted')
s.box(270,234,570,36,'raised',r=5);s.text(282,242,'v8project.yaml',17);s.text(815,241,'⌄',17,'gold')
s.box(1370,234,180,36,'raised',r=5);s.text(1382,242,'Открыть вне GUI ↗',16)
s.text(220,284,r'F:\1C\Projects\RT_VT\sppr_gitflic\v8project.yaml',16,'muted')
s.box(220,330,1330,444,'bg',r=5)
lines=['# Настройки v8-runner','workPath: build','format: EDT','builder: IBMCMD','infobase:','  connection: File=build/ib','  user: Admin','tests:','  execution_timeout_seconds: 3600','  yaxunit:','    timeouts:','      startup_ms: 300000','      run_ms: 1200000','      total_ms: 1200000','  va:','    params_path: tools/VAParams.json','    profile: all']
for i,line in enumerate(lines):
    s.text(231,341+i*24,str(i+1),15,'faint',mono=True)
    s.text(276,341+i*24,line,16,'muted' if line.startswith('#') else 'text',mono=True)
s.text(220,789,'UTF-8 · YAML',15,'muted')
s.im.save(ROOT/'images/2026-10-07-project-runner.png')

s=base('Файлы YAML')
s.text(220,242,'Файл',16,'muted')
s.box(270,234,770,36,'raised',r=5);s.text(282,242,'v8project.local.yaml · нет файла',17);s.text(1015,241,'⌄',17,'gold')
s.box(220,330,1330,444,'bg',r=5)
s.text(248,356,'v8project.local.yaml не создан',20,bold=True)
s.box(248,404,380,36,'gold',r=5);s.text(263,411,'Создать v8project.local.yaml',17,'bg',True)
s.im.save(ROOT/'images/2026-10-07-project-runner-missing.png')

# Narrow window: stacked controls and a single bounded form scroll area.
s=Canvas();s.im=s.im.crop((0,0,1024,720));s.d=__import__('PIL.ImageDraw',fromlist=['Draw']).Draw(s.im)
s.d.rectangle((0,0,1024,28),fill='#eff7df');s.d.text((10,4),'v8-ci 0.1.14',font=font(14),fill='#10161e')
s.text(16,56,'v8-ci',24,bold=True);s.box(170,40,838,62)
s.text(182,44,'Локальный репозиторий',14,'muted');s.text(182,72,r'F:\1C\Projects\RT_VT\sppr_gitflic',15);s.box(960,64,34,28,'raised',r=4);s.text(969,68,'…',15)
for i,label in enumerate(['Запуск','Проект','Базы и профили','Конвейер','Тесты','Docker','Интеграции','История']):
    if i==1:s.box(8,120+i*35,150,30,'raised',r=4)
    s.text(17,125+i*35,label,15)
s.box(170,114,838,538);s.text(185,125,'Проект',21,bold=True)
s.box(698,124,293,30,'raised',r=5);s.text(710,129,'Копировать из проекта…',15)
s.box(185,166,252,32,'raised',r=5);s.text(196,171,'Редактировать YAML…',16)
s.text(185,214,'v8ci.yaml · Схема 2',15,'muted');s.box(840,207,151,30,'raised',r=5);s.text(850,213,'Редактор YAML',15)
field(s,185,251,'Pipeline по умолчанию','ci-develop',795,True)
field(s,185,327,'Профиль по умолчанию','file',795,True)
s.text(185,407,'Очистка после сборки',17,bold=True);s.text(190,440,'✓  Включена',17,'gold')
field(s,475,408,'Таймаут очистки','10m',505)
s.box(185,486,795,38,'raised',r=5);s.text(197,495,'›  Подготовка базы',16)
s.box(185,534,795,38,'raised',r=5);s.text(197,543,'›  Общая среда выполнения',16)
s.box(185,582,795,38,'raised',r=5);s.text(197,591,'›  Доступы и политика хоста',16)
s.box(994,248,5,366,'border',edge=None,r=2)
s.text(185,680,'Изменения сохранены',15,'muted');s.box(840,670,168,34,'raised',r=5);s.text(867,678,'Сохранить',16,'faint')
s.im.save(ROOT/'images/2026-10-07-project-ci-narrow.png')

# Invalid draft: syntax feedback uses the fixed editor status area.
s=base('Файлы YAML')
s.d.rectangle((210,836,1400,880),fill=C['bg']);s.text(220,846,'1 файл изменён · ошибка YAML',16,'red')
s.text(220,242,'Файл',16,'muted');s.box(270,234,720,36,'raised',edge='red',r=5)
s.text(282,242,'v8project.yaml · изменён · ошибка',17);s.text(963,241,'⌄',17,'gold')
s.text(220,284,r'F:\1C\Projects\RT_VT\sppr_gitflic\v8project.yaml',16,'muted')
s.box(220,330,1330,444,'bg',r=5)
for i,line in enumerate(['workPath: build','tests: [','  yaxunit:']):
    s.text(231,341+i*24,str(i+1),15,'faint',mono=True);s.text(276,341+i*24,line,16,mono=True)
s.text(220,789,'Строка 3: некорректный YAML · Перейти к строке',16,'red')
s.im.save(ROOT/'images/2026-10-07-project-runner-error.png')
