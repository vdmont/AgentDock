# -*- coding: utf-8 -*-
# v2：边缘检测法测任务栏上沿与弹窗底边。
import sys
from PIL import Image

def rows_profile(img, y_from, y_to):
    px = img.load()
    w = img.size[0]
    prof = []
    for y in range(y_from, y_to):
        prev = [px[x, y - 1] for x in (w // 6, w // 2, 5 * w // 6)] if y > y_from else None
        cur = [px[x, y] for x in (w // 6, w // 2, 5 * w // 6)]
        edge = 0
        if prev:
            for a, b in zip(prev, cur):
                edge += abs(a[0] - b[0]) + abs(a[1] - b[1]) + abs(a[2] - b[2])
        prof.append((y, edge, cur))
    return prof

def analyze(path, label):
    img = Image.open(path).convert("RGB")
    w, h = img.size
    px = img.load()

    # 底部 220 行的边缘强度剖面
    prof = rows_profile(img, h - 220, h)

    # 任务栏上沿 = 边缘强度最大的整宽边缘（三个采样点都有强边缘）
    best = None
    for (y, edge, cur) in prof:
        if best is None or edge > best[1]:
            best = (y, edge, cur)
    taskbar_top = best[0]

    # 任务栏颜色（任务栏中部）
    bar_color = px[w // 2, taskbar_top + 20]

    # 弹窗面板底边：在面板中央列，从 taskbar_top - 1 向上找连续面板色段
    # 面板色 = 比 taskbar 亮的颜色（toast/弹窗面板都比任务栏亮）
    def bright(p):
        return (p[0] + p[1] + p[2]) / 3.0
    bar_bright = bright(bar_color)

    col = w // 2
    # 从 taskbar_top - 2 向上扫描，跳过暗色行（间隙+阴影），碰到亮的连续段即面板
    y = taskbar_top - 2
    gap_rows = 0
    panel_bottom = None
    while y > taskbar_top - 60:
        p = px[col, y]
        if bright(p) > bar_bright + 6:
            panel_bottom = y
            break
        gap_rows += 1
        y -= 1
    if panel_bottom is None:
        # 面板紧贴或重叠：panel_bottom = 第一个与任务栏色差异行的位置
        panel_bottom = taskbar_top
        gap = 0
    else:
        gap = taskbar_top - panel_bottom

    # 面板颜色与顶部（供确认）
    panel_color = px[col, panel_bottom]
    pt = panel_bottom
    while pt > 0 and bright(px[col, pt]) > bar_bright + 6:
        pt -= 1
    panel_top = pt + 1

    # 面板左右范围（在 panel_top+15 行）
    row_y = min(panel_top + 15, taskbar_top - 2)
    x1 = 0
    while x1 < w and bright(px[x1, row_y]) <= bar_bright + 6:
        x1 += 1
    x2 = w - 1
    while x2 > 0 and bright(px[x2, row_y]) <= bar_bright + 6:
        x2 -= 1

    taskbar_h = h - taskbar_top
    print(f"{label}: size={w}x{h}")
    print(f"  taskbar_top={taskbar_top} taskbar_h={taskbar_h} bar_rgb={bar_color} (edge at row {taskbar_top} strength={best[1]})")
    print(f"  panel: top={panel_top} bottom={panel_bottom} rgb={panel_color} x=[{x1},{x2}]")
    print(f"  gap = taskbar_top - panel_bottom = {taskbar_top - panel_bottom}")
    print(f"  ratio gap/taskbar_h = {(taskbar_top - panel_bottom) / taskbar_h:.3f}")
    return (taskbar_top - panel_bottom), taskbar_h

g1, h1 = analyze(r"C:\Users\Vale_de_Mont\.dsh\attachments\v1\objects\a8\a8492d26cdb4b3ff97c841a557563a40f6f2aee4ea91a1714e2ae8a07a8368f7", "A AgentDock flyout")
g2, h2 = analyze(r"C:\Users\Vale_de_Mont\.dsh\attachments\v1\objects\03\032d0252bbbb5b9a8e6e2705e82eda142a9f45f1c7fc64054884f01c06155564", "B system toast")

print()
if h2:
    print(f"B 系统间隙（按任务栏高度归一）: {g2}/{h2} = {g2 / h2:.3f} 个任务栏高度")
    print(f"若系统任务栏 48 DIP 高，则系统间隙 = {g2 / h2 * 48:.1f} DIP")
