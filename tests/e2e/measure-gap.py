# -*- coding: utf-8 -*-
# 测量两张截图：任务栏上沿、弹窗面板底边、间隙、任务栏高度。
import sys
from PIL import Image

def analyze(path, label):
    img = Image.open(path).convert("RGB")
    w, h = img.size
    px = img.load()

    # 采样列：面板所在的中央区域
    center_x = w // 2

    # 1) 任务栏：从底部往上，找"横贯整宽的均匀暗色带"的上沿。
    #    判定：连续多行，每行左右两端与中央的颜色都接近（任务栏整宽同色）。
    def row_uniform_dark(y):
        c1 = px[10, y]
        c2 = px[w // 2, y]
        c3 = px[w - 10, y]
        def close(a, b):
            return abs(a[0]-b[0]) <= 6 and abs(a[1]-b[1]) <= 6 and abs(a[2]-b[2]) <= 6
        return close(c1, c2) and close(c2, c3)

    taskbar_top = None
    # 从图像底部向上找连续 8 行均匀的带，再向上扩展直到不均匀
    y = h - 1
    # 跳过可能的圆角
    while y > h - 40 and not row_uniform_dark(y):
        y -= 1
    band_bottom = y
    while y > 0 and row_uniform_dark(y):
        y -= 1
    taskbar_top = y + 1
    taskbar_h = h - taskbar_top

    # 2) 任务栏颜色
    bar_color = px[center_x, taskbar_top + (taskbar_h // 2)]

    # 3) 弹窗面板底边：在中央列，从 taskbar_top - 2 向上扫，
    #    找与任务栏颜色明显不同（更亮）的面板色连续段的结束位置。
    def bright(p):
        return (p[0] + p[1] + p[2]) / 3.0

    bar_bright = bright(bar_color)
    col = center_x
    panel_bottom = None
    y = taskbar_top - 1
    # 先向上跳过与任务栏色相近的行（间隙或阴影）
    while y > 0 and abs(bright(px[col, y]) - bar_bright) <= 8:
        y -= 1
    panel_bottom = y  # 第一个面板色像素
    # 面板色
    panel_color = px[col, panel_bottom]
    # 向上验证面板连续存在（至少 40px）
    verify_top = panel_bottom
    while verify_top > 0 and abs(bright(px[col, verify_top]) - bright(panel_color)) <= 10:
        verify_top -= 1
    panel_top = verify_top + 1

    # 4) 面板左右边界：在 panel_top+10 的行扫左右
    row_y = min(panel_top + 10, taskbar_top - 2)
    x1 = 0
    while x1 < w and abs(bright(px[x1, row_y]) - bright(panel_color)) > 12:
        x1 += 1
    x2 = w - 1
    while x2 > 0 and abs(bright(px[x2, row_y]) - bright(panel_color)) > 12:
        x2 -= 1

    gap = taskbar_top - panel_bottom

    print(f"{label}: size={w}x{h}")
    print(f"  taskbar_top={taskbar_top} taskbar_h={taskbar_h} bar_rgb={bar_color}")
    print(f"  panel_bottom={panel_bottom} panel_top={panel_top} panel_rgb={panel_color}")
    print(f"  panel_x=[{x1},{x2}]  gap(taskbar_top - panel_bottom)={gap}")
    return gap, taskbar_h

g1, h1 = analyze(r"C:\Users\Vale_de_Mont\.dsh\attachments\v1\objects\a8\a8492d26cdb4b3ff97c841a557563a40f6f2aee4ea91a1714e2ae8a07a8368f7", "A AgentDock flyout")
g2, h2 = analyze(r"C:\Users\Vale_de_Mont\.dsh\attachments\v1\objects\03\032d0252bbbb5b9a8e6e2705e82eda142a9f45f1c7fc64054884f01c06155564", "B system toast")

print()
print(f"A gap/taskbarH = {g1}/{h1} = {g1 / h1:.3f}")
print(f"B gap/taskbarH = {g2}/{h2} = {g2 / h2:.3f}")
print(f"B gap in 'taskbar-height units': {g2 / h2:.3f}")
