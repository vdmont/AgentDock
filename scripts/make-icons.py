# -*- coding: utf-8 -*-
"""生成 AgentDock 应用图标与连接器图标。

产物:
  src/AgentDock.App/Assets/AppIcon.ico     多尺寸 ICO (256/128/64/48/32/24/16)
  src/AgentDock.App/Assets/AppIcon.svg     SVG 源文件（矢量母版）
  tools/codex-agentdock-mcp/codex-icon.png
  tools/mcode-agentdock-bridge/mcode-icon.png
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parent.parent


def rounded_tile(size, radius_ratio=0.22):
    """透明画布 + 圆角方形底板，返回 (canvas, draw)。"""
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    draw = ImageDraw.Draw(canvas)
    radius = int(size * radius_ratio)
    draw.rounded_rectangle([0, 0, size - 1, size - 1], radius=radius, fill=(15, 23, 42, 255))
    return canvas, draw


def vertical_gradient(tile, top, bottom):
    """在圆角底板上叠加垂直渐变。"""
    size = tile.size[0]
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        [0, 0, size - 1, size - 1], radius=int(size * 0.22), fill=255)
    grad = Image.new("RGBA", (size, size))
    for y in range(size):
        t = y / max(1, size - 1)
        row = tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(4))
        ImageDraw.Draw(grad).line([(0, y), (size, y)], fill=row)
    tile.paste(grad, (0, 0), mask)


def draw_app_icon(target=2048):
    """塔台/泊位主题：中心枢纽 + 三个节点 + 连线。"""
    s = int(target)
    canvas, _ = rounded_tile(s, 0.22)
    vertical_gradient(canvas, (11, 18, 36, 255), (30, 41, 59, 255))
    draw = ImageDraw.Draw(canvas)

    cx, cy = s // 2, s // 2
    hub = int(s * 0.14)          # 枢纽半边长
    hub_radius = int(s * 0.045)
    node_r = int(s * 0.085)      # 节点半径
    ring = max(2, int(s * 0.012))

    # 中心柔光
    glow = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    ImageDraw.Draw(glow).ellipse(
        [cx - hub * 2.4, cy - hub * 2.4, cx + hub * 2.4, cy + hub * 2.4],
        fill=(56, 189, 248, 70))
    glow = glow.filter(ImageFilter.GaussianBlur(s * 0.05))
    canvas.alpha_composite(glow)

    # 节点位置：上、左下、右下
    import math
    nodes = []
    for angle in (-90, 150, 30):
        nx = cx + int(math.cos(math.radians(angle)) * s * 0.26)
        ny = cy + int(math.sin(math.radians(angle)) * s * 0.26)
        nodes.append((nx, ny))

    # 连线（枢纽 -> 节点）
    line_color = (56, 189, 248, 190)
    for nx, ny in nodes:
        draw.line([cx, cy, nx, ny], fill=line_color, width=max(3, int(s * 0.022)))

    # 枢纽圆角方块
    draw.rounded_rectangle(
        [cx - hub, cy - hub, cx + hub, cy + hub],
        radius=hub_radius, fill=(56, 189, 248, 255))
    draw.rounded_rectangle(
        [cx - hub, cy - hub, cx + hub, cy + hub],
        radius=hub_radius, outline=(255, 255, 255, 230), width=ring)

    # 枢纽内部刻痕（塔台窗户）
    for k in (-0.45, 0.0, 0.45):
        draw.rounded_rectangle(
            [cx + int(hub * (k - 0.16)), cy - int(hub * 0.42),
             cx + int(hub * (k + 0.16)), cy + int(hub * 0.42)],
            radius=int(s * 0.012), fill=(11, 18, 36, 235))

    # 节点
    node_colors = [(34, 211, 238, 255), (52, 211, 153, 255), (167, 139, 250, 255)]
    for (nx, ny), color in zip(nodes, node_colors):
        draw.ellipse([nx - node_r, ny - node_r, nx + node_r, ny + node_r], fill=color)
        draw.ellipse([nx - node_r, ny - node_r, nx + node_r, ny + node_r],
                     outline=(255, 255, 255, 235), width=ring)
        # 节点内点
        inner = int(node_r * 0.42)
        draw.ellipse([nx - inner, ny - inner, nx + inner, ny + inner], fill=(255, 255, 255, 200))

    return canvas


def draw_letter_icon(bg, accent, glyph_lines, underscore=None):
    """连接器图标：圆角底板 + 大号符号。glyph_lines 为线段列表（相对坐标 0-1）。"""
    s = 1024
    canvas, _ = rounded_tile(s)
    vertical_gradient(canvas, bg, tuple(max(0, c - 18) for c in bg[:3]) + (255,))
    draw = ImageDraw.Draw(canvas)

    pad = int(s * 0.09)
    accent_solid = accent if len(accent) == 4 else accent + (255,)
    draw.rounded_rectangle([pad, pad, s - pad, s - pad], radius=int(s * 0.16),
                           outline=accent_solid, width=int(s * 0.028))

    width = int(s * 0.075)
    if len(accent) == 3:
        accent = accent + (255,)
    for (x1, y1, x2, y2) in glyph_lines:
        draw.line([x1 * s, y1 * s, x2 * s, y2 * s], fill=(255, 255, 255, 255), width=width)
    if underscore:
        x1, y1, x2, y2 = underscore
        draw.line([x1 * s, y1 * s, x2 * s, y2 * s], fill=accent, width=width)
    return canvas


def draw_dsh_icon():
    """DeepSeek Harness 连接器图标：深蓝底板 + 鲸鱼跃水曲线。"""
    s = 1024
    canvas, _ = rounded_tile(s)
    vertical_gradient(canvas, (10, 14, 34, 255), (23, 31, 58, 255))
    draw = ImageDraw.Draw(canvas)

    blue = (77, 107, 254, 255)

    # 鲸鱼身体：大椭圆（头部圆润，尾部收窄用两段叠加）
    body_box = [int(s * 0.16), int(s * 0.34), int(s * 0.80), int(s * 0.74)]
    draw.ellipse(body_box, fill=blue)
    # 尾鳍：两片三角
    tail_x = int(s * 0.78)
    tail_y = int(s * 0.52)
    draw.polygon(
        [(tail_x, tail_y), (int(s * 0.94), int(s * 0.38)), (int(s * 0.90), int(s * 0.56))],
        fill=blue)
    draw.polygon(
        [(tail_x, tail_y), (int(s * 0.94), int(s * 0.70)), (int(s * 0.86), int(s * 0.66))],
        fill=blue)
    # 腹部浅色
    draw.ellipse(
        [int(s * 0.22), int(s * 0.58), int(s * 0.72), int(s * 0.80)],
        fill=(150, 170, 255, 255))
    # 眼睛
    eye_r = int(s * 0.022)
    eye_x, eye_y = int(s * 0.28), int(s * 0.50)
    draw.ellipse([eye_x - eye_r, eye_y - eye_r, eye_x + eye_r, eye_y + eye_r], fill=(10, 14, 34, 255))
    # 水花：三道弧线
    spray = (150, 170, 255, 220)
    for k, w in ((0.10, 6), (0.16, 5), (0.075, 4)):
        draw.arc([int(s * (0.40 - k)), int(s * (0.16)), int(s * (0.40 + k)), int(s * (0.16 + 2 * k))],
                 start=180, end=360, fill=spray, width=max(3, int(s * 0.006)) if w else w)

    # 鲸鱼白色描边
    draw.ellipse(body_box, outline=(255, 255, 255, 220), width=max(4, int(s * 0.012)))
    return canvas


def app_icon_svg():
    return """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <defs>
    <linearGradient id="bg" x1="0" y1="0" x2="0" y2="1">
      <stop offset="0" stop-color="#0B1224"/>
      <stop offset="1" stop-color="#1E293B"/>
    </linearGradient>
    <radialGradient id="glow" cx="0.5" cy="0.5" r="0.5">
      <stop offset="0" stop-color="#38BDF8" stop-opacity="0.45"/>
      <stop offset="1" stop-color="#38BDF8" stop-opacity="0"/>
    </radialGradient>
  </defs>
  <rect x="0" y="0" width="256" height="256" rx="56" fill="url(#bg)"/>
  <circle cx="128" cy="128" r="86" fill="url(#glow)"/>
  <g stroke="#38BDF8" stroke-opacity="0.75" stroke-width="6">
    <line x1="128" y1="128" x2="128" y2="58"/>
    <line x1="128" y1="128" x2="75" y2="170"/>
    <line x1="128" y1="128" x2="181" y2="170"/>
  </g>
  <rect x="92" y="92" width="72" height="72" rx="12" fill="#38BDF8" stroke="#FFFFFF" stroke-opacity="0.9" stroke-width="3"/>
  <g fill="#0B1224" fill-opacity="0.92">
    <rect x="103" y="102" width="12" height="34" rx="3"/>
    <rect x="122" y="102" width="12" height="34" rx="3"/>
    <rect x="141" y="102" width="12" height="34" rx="3"/>
  </g>
  <g stroke="#FFFFFF" stroke-opacity="0.92" stroke-width="3" fill="none">
    <circle cx="128" cy="50" r="22" fill="#22D3EE"/>
    <circle cx="68" cy="184" r="22" fill="#34D399"/>
    <circle cx="188" cy="184" r="22" fill="#A78BFA"/>
  </g>
  <g fill="#FFFFFF" fill-opacity="0.8">
    <circle cx="128" cy="50" r="9"/>
    <circle cx="68" cy="184" r="9"/>
    <circle cx="188" cy="184" r="9"/>
  </g>
</svg>
"""


def main():
    assets = ROOT / "src" / "AgentDock.App" / "Assets"
    assets.mkdir(parents=True, exist_ok=True)

    app = draw_app_icon()
    ico_path = assets / "AppIcon.ico"
    app.resize((256, 256), Image.LANCZOS).save(
        ico_path, format="ICO",
        sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (24, 24), (16, 16)])
    (assets / "AppIcon.svg").write_text(app_icon_svg(), encoding="utf-8")

    codex = draw_letter_icon(
        (13, 17, 23, 255), (16, 163, 127, 255),
        [(0.30, 0.34, 0.52, 0.50), (0.52, 0.50, 0.34, 0.66)],
        underscore=(0.58, 0.66, 0.74, 0.66))
    codex.resize((256, 256), Image.LANCZOS).save(ROOT / "tools" / "codex-agentdock-mcp" / "codex-icon.png")

    mcode = draw_letter_icon(
        (24, 12, 14, 255), (255, 90, 95, 255),
        [(0.26, 0.68, 0.26, 0.32), (0.26, 0.32, 0.50, 0.56), (0.50, 0.56, 0.74, 0.32), (0.74, 0.32, 0.74, 0.68)])
    mcode.resize((256, 256), Image.LANCZOS).save(ROOT / "tools" / "mcode-agentdock-bridge" / "mcode-icon.png")

    dsh = draw_dsh_icon()
    dsh.resize((256, 256), Image.LANCZOS).save(ROOT / "tools" / "dsh-agentdock-bridge" / "dsh-icon.png")

    print("icons written:")
    for p in [ico_path, assets / "AppIcon.svg",
              ROOT / "tools" / "codex-agentdock-mcp" / "codex-icon.png",
              ROOT / "tools" / "mcode-agentdock-bridge" / "mcode-icon.png",
              ROOT / "tools" / "dsh-agentdock-bridge" / "dsh-icon.png"]:
        print("  ", p, p.stat().st_size, "bytes")


if __name__ == "__main__":
    main()
