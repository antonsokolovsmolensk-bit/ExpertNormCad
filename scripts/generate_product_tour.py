#!/usr/bin/env python3
"""Build a lightweight 2-minute ExpertNormCAD feature overview for GitHub releases."""
import argparse
import math
import os
import subprocess
import tempfile

import imageio_ffmpeg
import numpy as np
from PIL import Image, ImageDraw, ImageFont

W, H, FPS = 1280, 720, 15
DURATIONS = [8.5] + [14.8] * 7 + [12.7]
TRANSITION = 0.6

SCENES = [
    ("EXPERTNORMCAD", "Семь направлений. Одна среда.",
     "От исходных данных — к проверенному инженерному результату.",
     ["Общий проект и координатная основа", "Аудит • расчёты • проектирование",
      "Камеральная обработка • выпуск планшетов"], "overview"),
    ("01 / 07  •  АУДИТ И СЕТИ", "Инженерная схема под контролем",
     "CAD-данные, сети, слои и границы проекта — в одном рабочем пространстве.",
     ["Анализ геометрии и пересечений", "Слои, узлы, статусы и фильтры",
      "2D / 3D, спутник и ортофото"], "map"),
    ("02 / 07  •  ДОРОГИ И МОСТЫ", "Трасса, профиль, мост",
     "От коридора и вариантов трассы — к проектным материалам.",
     ["Мастер трассы и сравнение вариантов", "Редактор трассы и профиля",
      "Перекладка сетей, документы и смета"], "road"),
    ("03 / 07  •  ЖБК И НАГРУЗКИ", "Расчётные сценарии",
     "Железобетон, основания и передача расчётных данных.",
     ["Расчёт элементов по СП 63", "Обратные проверки СП 24 / СП 63",
      "Экспорт для ЛИРА-САПР и 3D-двойник"], "rc"),
    ("04 / 07  •  ТЗ И ПИР", "От задания — к задачам",
     "Сбор исходных сведений, оценка ПИР и подготовка материалов.",
     ["Разбор технического задания", "ИГИ, скважины и пересчёт ПИР",
      "Задачи, DOCX и презентация PPTX"], "pir"),
    ("05 / 07  •  АДМИНИСТРИРОВАНИЕ", "Объекты и сервер",
     "Реестр, планшеты и синхронизация проектных данных.",
     ["Карточки и реестр объектов", "Серверная папка / Seafile",
      "Индексация и контроль соединения"], "admin"),
    ("06 / 07  •  КАМЕРАЛЬНАЯ ОБРАБОТКА", "Полевые данные становятся картой",
     "Точки, фото, ортофото и 3D в отдельном камеральном окне.",
     ["Сшивка точек и автообработка поля", "GoPro, Insta360, панорамы",
      "Орто-план МСК-25, COLMAP и CAD-экспорт"], "field"),
    ("07 / 07  •  SCANMERGECAD", "От чертежа — к альбому",
     "Автоматическая передача проекта и раскладка планшетов.",
     ["DWG/DXF и граница из главного окна", "Спутниковые тайлы текущего провайдера",
      "Автораскладка, ручная правка и экспорт"], "sheets"),
    ("EXPERTNORMCAD", "Единый проектный поток",
     "Семь специализированных направлений — от проверки данных до выпуска материалов.",
     ["Общие исходные данные", "Контроль инженера на каждом этапе",
      "Одна связанная рабочая среда"], "final"),
]

def get_fonts():
    candidates = [
        ("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
         "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"),
        (r"C:\Windows\Fonts\arial.ttf", r"C:\Windows\Fonts\arialbd.ttf"),
    ]
    for regular, bold in candidates:
        if os.path.exists(regular) and os.path.exists(bold):
            return regular, bold
    raise RuntimeError("A Unicode TrueType font is required for Russian captions.")

def make_scene(index, scene, regular, bold):
    kicker, title, subtitle, bullets, kind = scene
    font = lambda size, is_bold=False: ImageFont.truetype(bold if is_bold else regular, size)
    xx, yy = np.meshgrid(np.arange(W), np.arange(H))
    t = np.clip((xx / W) * 0.55 + (yy / H) * 0.45, 0, 1)
    c1 = np.array([7, 16, 32], dtype=np.float32)
    c2 = np.array([15, 48, 78], dtype=np.float32)
    arr = (c1[None, None, :] * (1 - t[:, :, None]) +
           c2[None, None, :] * t[:, :, None]).astype(np.uint8)
    im = Image.fromarray(arr, "RGB")
    d = ImageDraw.Draw(im, "RGBA")

    for x in range(0, W, 48):
        d.line((x, 0, x, H), fill=(100, 160, 195, 18), width=1)
    for y in range(0, H, 48):
        d.line((0, y, W, y), fill=(100, 160, 195, 18), width=1)

    d.rounded_rectangle((48, 36, 112, 92), radius=12,
                        fill=(36, 120, 220), outline=(115, 215, 245), width=2)
    d.text((80, 64), "ENC", font=font(20, True), fill="white", anchor="mm")
    d.text((128, 42), "EXPERTNORMCAD", font=font(17, True), fill=(240, 248, 255))
    d.text((128, 68), "ИНЖЕНЕРНАЯ ПЛАТФОРМА", font=font(10, True), fill=(120, 210, 238))
    d.text((1230, 62), "ОБЗОР ФУНКЦИОНАЛЬНОСТИ • 2026",
           font=font(10, True), fill=(155, 190, 214), anchor="ra")

    d.text((55, 145), kicker.upper(), font=font(15, True), fill=(67, 213, 232))
    title_words, title_lines, current = title.split(), [], ""
    for word in title_words:
        candidate = (current + " " + word).strip()
        if d.textbbox((0, 0), candidate, font=font(39, True))[2] > 470 and current:
            title_lines.append(current)
            current = word
        else:
            current = candidate
    if current:
        title_lines.append(current)
    ty = 185
    for item in title_lines[:3]:
        d.text((54, ty), item, font=font(39, True), fill=(250, 253, 255))
        ty += 52
    d.rounded_rectangle((56, ty + 10, 165, ty + 16), radius=3, fill=(59, 211, 235))
    d.multiline_text((56, ty + 40), subtitle, font=font(17),
                     fill=(188, 214, 233), spacing=7)
    by = ty + 125
    for bullet in bullets:
        d.ellipse((58, by + 4, 75, by + 21), fill=(55, 205, 225))
        d.text((66, by + 12), "✓", font=font(11, True), fill=(5, 25, 40), anchor="mm")
        d.text((88, by), bullet, font=font(14), fill=(224, 238, 248))
        by += 48

    x0, y0, x1, y1 = 570, 130, 1230, 625
    d.rounded_rectangle((x0, y0, x1, y1), radius=20,
                        fill=(8, 18, 31, 245), outline=(72, 147, 185, 220), width=2)
    d.rounded_rectangle((x0 + 1, y0 + 1, x1 - 1, y0 + 48), radius=19,
                        fill=(19, 45, 71, 255))
    d.text((x0 + 20, y0 + 24), "ENC  |  " + title, font=font(13, True),
           fill=(236, 247, 255), anchor="lm")
    ax0, ay0, ax1, ay1 = x0 + 20, y0 + 68, x1 - 20, y1 - 20
    d.rounded_rectangle((ax0, ay0, ax1, ay1), radius=10,
                        fill=(16, 37, 53), outline=(54, 93, 115))

    if kind in ("map", "overview"):
        for x in range(ax0 + 15, ax1, 36):
            d.line((x, ay0, x, ay1), fill=(88, 140, 160, 40))
        for y in range(ay0 + 15, ay1, 36):
            d.line((ax0, y, ax1, y), fill=(88, 140, 160, 40))
        paths = [
            [(ax0+20, ay0+290), (ax0+150, ay0+180), (ax0+280, ay0+210), (ax0+420, ay0+90), (ax1-30, ay0+150)],
            [(ax0+30, ay0+65), (ax0+210, ay0+130), (ax0+350, ay0+70), (ax0+500, ay0+260)],
            [(ax0+80, ay0+360), (ax0+220, ay0+290), (ax0+400, ay0+340), (ax1-40, ay0+380)],
        ]
        for path, color in zip(paths, [(55,208,225), (75,150,255), (65,210,160)]):
            d.line(path, fill=color, width=5, joint="curve")
        for i in range(30):
            px = ax0 + 20 + (i * 67) % (ax1 - ax0 - 40)
            py = ay0 + 20 + (i * 43) % (ay1 - ay0 - 40)
            d.ellipse((px-4, py-4, px+4, py+4), fill=(246, 182, 85))
    elif kind == "road":
        d.line([(ax0+20, ay0+190), (ax0+130, ay0+140), (ax0+250, ay0+160),
                (ax0+380, ay0+80), (ax1-20, ay0+115)],
               fill=(65, 210, 225), width=8, joint="curve")
        for j in range(1, 6):
            y = ay0 + 255 + j * 43
            d.line((ax0+10, y, ax1-10, y), fill=(90, 140, 160, 65))
        pts = [(ax0+20+i*4, ay0+360+35*math.sin(i/9)+18*math.sin(i/3)) for i in range(130)]
        d.line(pts, fill=(70, 220, 170), width=4)
    elif kind == "rc":
        d.rectangle((ax0+130, ay0+70, ax0+440, ay0+350), outline=(70,210,225), width=9)
        for i in range(6):
            x = ax0 + 155 + i * 54
            d.line((x, ay0+70, x, ay0+350), fill=(232,168,87), width=4)
            d.line((x, ay0+25, x, ay0+55), fill=(250,110,110), width=4)
            d.polygon([(x-7,ay0+48),(x+7,ay0+48),(x,ay0+63)], fill=(250,110,110))
        d.text((ax0+480, ay0+100), "СП 24 / СП 63", font=font(18, True), fill=(160,224,235))
        d.text((ax0+480, ay0+155), "ЛИРА-САПР", font=font(18, True), fill=(160,224,235))
        d.text((ax0+480, ay0+215), "3D", font=font(35, True), fill=(160,224,235))
    elif kind == "pir":
        labels = [("Техническое задание",(52,145,215)), ("ИГИ / Скважины",(124,111,215)),
                  ("Расчёт ПИР",(40,170,145)), ("Задачи проекта",(203,142,65))]
        for i, (label, color) in enumerate(labels):
            y = ay0 + 10 + i * 92
            d.rounded_rectangle((ax0+12,y,ax0+320,y+72), radius=10,
                                fill=(21,48,68), outline=color, width=2)
            d.text((ax0+30,y+35), label, font=font(16, True),
                   fill=(242,248,255), anchor="lm")
        d.rounded_rectangle((ax0+350,ay0+10,ax1-12,ay1-12),radius=10,fill=(230,239,246))
        for i in range(9):
            y = ay0 + 45 + i * 42
            d.line((ax0+380,y,ax1-45,y),fill=(100,130,150),width=3 if i%3 else 5)
    elif kind == "admin":
        for i in range(3):
            x = ax0 + 18 + i * 195
            d.rounded_rectangle((x,ay0+65,x+170,ay0+310),radius=12,
                                fill=(20,50,73),outline=(70,160,195),width=2)
            d.rounded_rectangle((x+15,ay0+85,x+155,ay0+190),radius=8,
                                fill=(35+i*8,80+i*8,95+i*5))
            d.text((x+18,ay0+220),f"Объект 0{i+1}",font=font(15,True),fill=(238,247,255))
            d.text((x+18,ay0+252),["В работе","Синхронизация","Архив"][i],
                   font=font(12),fill=(148,211,230))
        d.text((ax0+110,ay1-58),"РЕЕСТР  ↔  СЕРВЕР",font=font(19,True),fill=(135,224,238))
    elif kind == "field":
        for r in range(3):
            for c in range(4):
                x, y = ax0+15+c*132, ay0+20+r*112
                color = (42+8*r,80+7*c,60+4*((r+c)%3))
                d.rounded_rectangle((x,y,x+122,y+102),radius=8,fill=color,
                                    outline=(125,178,143),width=1)
                for q in range(3):
                    px, py = x+25+q*33, y+25+(q*19)%58
                    d.ellipse((px-3,py-3,px+3,py+3),fill=(222,227,164))
        d.line([(ax0+35,ay1-38),(ax0+180,ay1-80),(ax0+330,ay1-45),(ax0+470,ay1-110)],
               fill=(60,222,230),width=5)
        for j, text in enumerate(["GoPro", "COLMAP", "МСК-25"]):
            d.text((ax0+510,ay0+130+j*55),text,font=font(18,True),fill=(210,240,250))
    elif kind == "sheets":
        d.rounded_rectangle((ax0,ay0,ax1,ay1),radius=10,fill=(43,75,58))
        for r in range(3):
            for c in range(4):
                x, y = ax0+55+c*125, ay0+45+r*115
                d.rounded_rectangle((x,y,x+110,y+98),radius=4,fill=(12,50,78),
                                    outline=(104,221,240),width=3)
                d.text((x+10,y+10),f"А{3 if (r+c)%2 else 4} • {r*4+c+1:02d}",
                       font=font(11,True),fill=(244,250,255))
        d.text((ax0+28,ay1-38),"DWG/DXF  +  ГРАНИЦА  +  ПОДЛОЖКА",
               font=font(14,True),fill=(240,248,255))
    elif kind == "final":
        names = ["ДАННЫЕ","АУДИТ","РАСЧЁТЫ","ПРОЕКТ","ВЫПУСК"]
        for i, name in enumerate(names):
            x = ax0 + 10 + i * 120
            d.rounded_rectangle((x,ay0+175,x+105,ay0+275),radius=12,
                                fill=(18,60,88),outline=(75,210,230),width=2)
            d.text((x+52,ay0+225),name,font=font(12,True),fill=(244,251,255),anchor="mm")
            if i < 4:
                d.line((x+107,ay0+225,x+119,ay0+225),fill=(78,220,232),width=4)
        d.text((ax0+150,ay0+340),"EXPERTNORMCAD",font=font(30,True),fill=(240,250,255))

    d.line((50,665,1230,665),fill=(100,150,180,90),width=1)
    d.text((52,682),"Иллюстративная графика по функциям программы • не запись реального сеанса",
           font=font(10),fill=(135,163,188))
    d.text((1225,682),f"{index+1:02d} / 09",font=font(10,True),
           fill=(135,163,188),anchor="ra")
    return im

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", default="ExpertNormCAD-Overview.mp4")
    args = parser.parse_args()
    regular, bold = get_fonts()
    with tempfile.TemporaryDirectory(prefix="enc-tour-") as temp:
        paths = []
        for i, scene in enumerate(SCENES):
            path = os.path.join(temp, f"slide_{i+1:02d}.png")
            make_scene(i, scene, regular, bold).save(path, optimize=True)
            paths.append(path)

        ffmpeg = imageio_ffmpeg.get_ffmpeg_exe()
        cmd = [ffmpeg, "-y"]
        for path, duration in zip(paths, DURATIONS):
            cmd += ["-loop", "1", "-framerate", str(FPS), "-t", str(duration), "-i", path]

        filters = []
        for i in range(len(paths)):
            filters.append(
                f"[{i}:v]scale={W}:{H},setsar=1,fps={FPS},"
                f"zoompan=z='min(zoom+0.00018,1.045)':"
                f"x='iw/2-(iw/zoom/2)':y='ih/2-(ih/zoom/2)':"
                f"d=1:s={W}x{H}:fps={FPS},format=yuv420p[v{i}]"
            )
        previous = "v0"
        elapsed = DURATIONS[0]
        for i in range(1, len(paths)):
            label = f"xf{i}"
            offset = elapsed - TRANSITION * i
            filters.append(
                f"[{previous}][v{i}]xfade=transition=fade:duration={TRANSITION}:"
                f"offset={offset:.3f}[{label}]"
            )
            previous = label
            elapsed += DURATIONS[i]

        cmd += [
            "-filter_complex", ";".join(filters), "-map", f"[{previous}]",
            "-an", "-c:v", "libx264", "-preset", "fast", "-crf", "22",
            "-pix_fmt", "yuv420p", "-movflags", "+faststart", args.output
        ]
        subprocess.run(cmd, check=True)
    print(f"Created {args.output} ({os.path.getsize(args.output)} bytes)")

if __name__ == "__main__":
    main()
