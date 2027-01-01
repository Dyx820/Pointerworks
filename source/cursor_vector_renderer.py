"""Palette-independent vector templates and CUR/ANI renderer for 指色."""

from __future__ import annotations

import json
import math
import struct
from pathlib import Path

from PIL import Image, ImageDraw


ROOT = Path(__file__).resolve().parent
SCHEMA_PATH = ROOT / "cursor-vectors.json"
with SCHEMA_PATH.open("r", encoding="utf-8") as source:
    SCHEMA = json.load(source)
STYLE_PATH = ROOT / "cursor-render-styles.json"
with STYLE_PATH.open("r", encoding="utf-8") as source:
    STYLES = json.load(source)

CANVAS = int(SCHEMA["canvas"])
SIZES = tuple(int(value) for value in SCHEMA["sizes"])
CLICK_DRAG = SCHEMA["animation"]["clickDrag"]
SYSTEM_ANIMATION = SCHEMA["animation"]["systemAnimation"]
ROLES = SCHEMA["roles"]
ROLE_BY_NAME = {role["name"]: role for role in ROLES}
COMPONENTS = SCHEMA["components"]
COMPONENT_TREATMENTS = STYLES["components"]
ROLE_TREATMENTS = STYLES["roles"]
TREATMENT_HANDLERS = STYLES["treatments"]
SUPERSAMPLE = 8
ARROW_REFERENCE_PATH = ROOT / "codex-original-cursor.png"


def validate_catalog():
    names = [role["name"] for role in ROLES]
    if len(names) != len(set(names)) or len(ROLES) != 17:
        raise ValueError("cursor-vectors.json must define 17 unique roles")
    if set(names) != set(ROLE_TREATMENTS):
        raise ValueError("render style map must cover every cursor role")
    if set(COMPONENTS) != set(COMPONENT_TREATMENTS):
        raise ValueError("render style map must cover every vector component")
    if not SIZES or any(size < 1 for size in SIZES) or len(SIZES) != len(set(SIZES)):
        raise ValueError("cursor sizes must be positive and unique")
    if int(CLICK_DRAG["frameCount"]) < 2 or float(CLICK_DRAG["scaleStart"]) <= 0 or float(CLICK_DRAG["scaleEnd"]) <= 0:
        raise ValueError("click/drag frame settings are invalid")
    if int(SYSTEM_ANIMATION["frameCount"]) < 1 or int(SYSTEM_ANIMATION["rate"]) < 1:
        raise ValueError("system animation frame settings are invalid")
    color_fields = {"fill", "stroke", "color", "palette"}

    def validate_layers(layers, treatments, label):
        if len(layers) != len(treatments):
            raise ValueError("render style count does not match geometry layers: " + label)
        for layer, treatment in zip(layers, treatments):
            if color_fields.intersection(layer):
                raise ValueError("color data must stay outside cursor-vectors.json: " + label)
            if "use" in layer:
                if treatment is not None or layer["use"] not in COMPONENTS:
                    raise ValueError("invalid component treatment reference: " + label)
            elif treatment not in TREATMENT_HANDLERS:
                raise ValueError("missing render treatment: " + label)

    for name, layers in COMPONENTS.items():
        validate_layers(layers, COMPONENT_TREATMENTS[name], name)
    for role in ROLES:
        if role["motion"] not in ("static", "clickDrag", "systemAnimation"):
            raise ValueError("unsupported cursor motion class: " + role["name"])
        if role["format"] not in ("cur", "ani"):
            raise ValueError("unsupported cursor format: " + role["name"])
        if (role["format"] == "ani") != role["file"].lower().endswith(".ani"):
            raise ValueError("role format and filename disagree: " + role["name"])
        if role["motion"] == "clickDrag" and role["format"] != "cur":
            raise ValueError("click/drag frames require CUR: " + role["name"])
        for coordinate in role["hotspot"]:
            if coordinate < 0 or coordinate >= CANVAS:
                raise ValueError("hotspot outside template canvas: " + role["name"])
        validate_layers(role["layers"], ROLE_TREATMENTS[role["name"]], role["name"])
    return True


validate_catalog()


def _color(value, alpha=255):
    if len(value) == 3:
        return tuple(value) + (alpha,)
    return tuple(value[:3]) + (round(value[3] * alpha / 255),)


def _rounded_points(points, radius):
    if radius <= 0 or len(points) < 3:
        return points
    rounded = []
    for index, point in enumerate(points):
        previous = points[index - 1]
        following = points[(index + 1) % len(points)]
        incoming = (previous[0] - point[0], previous[1] - point[1])
        outgoing = (following[0] - point[0], following[1] - point[1])
        in_length = math.hypot(*incoming)
        out_length = math.hypot(*outgoing)
        inset = min(radius, in_length * 0.45, out_length * 0.45)
        if inset <= 0:
            continue
        start = (point[0] + incoming[0] / in_length * inset,
                 point[1] + incoming[1] / in_length * inset)
        end = (point[0] + outgoing[0] / out_length * inset,
               point[1] + outgoing[1] / out_length * inset)
        rounded.append(start)
        for step in range(1, 5):
            t = step / 4.0
            u = 1.0 - t
            rounded.append((u * u * start[0] + 2 * u * t * point[0] + t * t * end[0],
                            u * u * start[1] + 2 * u * t * point[1] + t * t * end[1]))
    return rounded


def _point(point, origin, scale, rotation, factor):
    x = origin[0] + (point[0] - origin[0]) * scale
    y = origin[1] + (point[1] - origin[1]) * scale
    if rotation:
        angle = math.radians(rotation)
        dx, dy = x - origin[0], y - origin[1]
        x = origin[0] + dx * math.cos(angle) - dy * math.sin(angle)
        y = origin[1] + dx * math.sin(angle) + dy * math.cos(angle)
    return (x * factor, y * factor)


def _flatten_path(commands):
    subpaths = []
    points = []
    current = (0.0, 0.0)
    start = current
    closed = False
    for command in commands:
        op = command[0]
        if op == "M":
            if points:
                subpaths.append((points, closed))
            current = (float(command[1]), float(command[2]))
            start = current
            points = [current]
            closed = False
        elif op == "L":
            current = (float(command[1]), float(command[2]))
            points.append(current)
        elif op == "Q":
            control = (float(command[1]), float(command[2]))
            end = (float(command[3]), float(command[4]))
            origin = current
            for step in range(1, 9):
                t = step / 8.0
                u = 1.0 - t
                points.append((u * u * origin[0] + 2 * u * t * control[0] + t * t * end[0],
                               u * u * origin[1] + 2 * u * t * control[1] + t * t * end[1]))
            current = end
        elif op == "C":
            first = (float(command[1]), float(command[2]))
            second = (float(command[3]), float(command[4]))
            end = (float(command[5]), float(command[6]))
            origin = current
            for step in range(1, 9):
                t = step / 8.0
                u = 1.0 - t
                points.append((u ** 3 * origin[0] + 3 * u * u * t * first[0] + 3 * u * t * t * second[0] + t ** 3 * end[0],
                               u ** 3 * origin[1] + 3 * u * u * t * first[1] + 3 * u * t * t * second[1] + t ** 3 * end[1]))
            current = end
        elif op == "Z":
            current = start
            closed = True
        else:
            raise ValueError("unsupported path command: " + str(op))
    if points:
        subpaths.append((points, closed))
    return subpaths


def _stroke(draw, points, color, width, closed=False, joint="curve"):
    if not points or color is None:
        return
    line = list(points)
    if closed and line[-1] != line[0]:
        line.append(line[0])
    scaled_width = max(1, round(width))
    draw.line(line, fill=color, width=scaled_width, joint=joint)
    if len(line) > 1 and scaled_width > 1:
        radius = scaled_width / 2.0
        for x, y in (line[0], line[-1]):
            if not closed:
                draw.ellipse((x - radius, y - radius, x + radius, y + radius), fill=color)


def _draw_layer(draw, layer, treatment_name, palette, origin, scale, rotation, factor, phase, depth=0):
    if depth > 8:
        raise ValueError("cursor component reference loop")
    if "use" in layer:
        component = COMPONENTS[layer["use"]]
        treatments = COMPONENT_TREATMENTS[layer["use"]]
        child_rotation = rotation + float(layer.get("rotation", 0))
        for child, child_treatment in zip(component, treatments):
            _draw_layer(draw, child, child_treatment, palette, origin, scale, child_rotation, factor, phase, depth + 1)
        return

    kind = layer["kind"]
    width_scale = scale * factor
    treatment = TREATMENT_HANDLERS[treatment_name]
    width = float(layer.get("strokeWidth", layer.get("width", 1))) * width_scale

    if kind == "spinner":
        if treatment != "edgeSpinner":
            raise ValueError("spinner requires a spinner treatment")
        center = _point(layer["center"], origin, scale, rotation, factor)
        inner = float(layer["innerRadius"]) * width_scale
        outer = float(layer["outerRadius"]) * width_scale
        count = int(layer["count"])
        alpha_start, alpha_end = int(layer["alphaStart"]), int(layer["alphaEnd"])
        for index in range(count):
            angle = math.tau * ((index + phase) / count)
            p1 = (center[0] + math.cos(angle) * inner, center[1] + math.sin(angle) * inner)
            p2 = (center[0] + math.cos(angle) * outer, center[1] + math.sin(angle) * outer)
            alpha = round(alpha_start + (alpha_end - alpha_start) * (index + 1) / count)
            _stroke(draw, [p1, p2], _color(palette["edge"], alpha), float(layer["width"]) * width_scale)
        return

    if kind == "ellipse":
        left, top, right, bottom = layer["bounds"]
        corners = [_point((left, top), origin, scale, rotation, factor),
                    _point((right, bottom), origin, scale, rotation, factor)]
        bounds = (corners[0][0], corners[0][1], corners[1][0], corners[1][1])
        fill = _color(palette["fill"] if treatment in ("body", "bodyWithEdgeStroke") else palette["edge"])
        stroke = _color(palette["edge"]) if treatment == "bodyWithEdgeStroke" else None
        draw.ellipse(bounds, fill=fill, outline=stroke, width=max(1, round(width)) if stroke else 1)
        return

    if kind == "polygon":
        source_points = _rounded_points(layer["points"], float(layer.get("cornerRadius", 0)))
        points = [_point(value, origin, scale, rotation, factor) for value in source_points]
        fill = _color(palette["fill"] if treatment in ("body", "bodyWithEdgeStroke") else palette["edge"])
        draw.polygon(points, fill=fill)
        if treatment == "bodyWithEdgeStroke":
            _stroke(draw, points, _color(palette["edge"]), width, closed=True)
        return

    if kind in ("line", "path"):
        if kind == "line":
            subpaths = [(layer["points"], False)]
        else:
            subpaths = _flatten_path(layer["commands"])
        for source_points, closed in subpaths:
            if closed and "cornerRadius" in layer:
                source_points = _rounded_points(source_points, float(layer["cornerRadius"]))
            points = [_point(value, origin, scale, rotation, factor) for value in source_points]
            if treatment in ("body", "edge") and closed:
                draw.polygon(points, fill=_color(palette["fill"] if treatment == "body" else palette["edge"]))
            elif treatment == "bodyWithEdgeStroke" and closed:
                draw.polygon(points, fill=_color(palette["fill"]))
                _stroke(draw, points, _color(palette["edge"]), width, closed=True)
            elif treatment == "edgeOutlineWithBodyCore":
                _stroke(draw, points, _color(palette["edge"]), width + 2 * width_scale, closed)
                _stroke(draw, points, _color(palette["fill"]), width, closed)
            elif treatment == "edgeStroke":
                _stroke(draw, points, _color(palette["edge"]), width, closed)
            else:
                raise ValueError("render treatment is incompatible with vector primitive: " + treatment_name)
        return

    raise ValueError("unsupported cursor vector primitive: " + kind)


def render_cursor(name, palette, size=32, scale=1.0, phase=0, scale_origin=None, supersample=SUPERSAMPLE):
    if name == "Arrow":
        return _render_arrow_reference(palette, size, scale, scale_origin)
    role = ROLE_BY_NAME[name]
    treatments = ROLE_TREATMENTS[name]
    origin = scale_origin or role.get("scaleOrigin", [16, 16])
    factor = size * supersample / CANVAS
    image = Image.new("RGBA", (size * supersample, size * supersample), (0, 0, 0, 0))
    draw = ImageDraw.Draw(image, "RGBA")
    rotation = float(role.get("rotation", 0))
    for layer, treatment in zip(role["layers"], treatments):
        _draw_layer(draw, layer, treatment, palette, origin, scale, rotation, factor, phase)
    return image.resize((size, size), Image.Resampling.LANCZOS)


def _render_arrow_reference(palette, size, scale, scale_origin=None):
    """Render Arrow from the retained raster template, preserving its alpha mask."""
    origin = scale_origin or ROLE_BY_NAME["Arrow"].get("scaleOrigin", [4.5, 3])
    factor = size / CANVAS
    reference = Image.open(ARROW_REFERENCE_PATH).convert("RGBA")
    width = max(1, round(23 * factor * scale))
    height = max(1, round(24 * factor * scale))
    reference = reference.resize((width, height), Image.Resampling.LANCZOS)
    reference = colorize_grayscale(reference, palette["fill"], palette["edge"])
    left = round((origin[0] * (1 - scale)) * factor)
    top = round((origin[1] * (1 - scale)) * factor)
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    canvas.alpha_composite(reference, (left, top))
    return canvas


def dib_bytes(image):
    width, height = image.size
    rgba = image.convert("RGBA")
    xor = bytearray()
    for y in range(height - 1, -1, -1):
        for x in range(width):
            r, g, b, a = rgba.getpixel((x, y))
            xor.extend((b, g, r, a))
    row = ((width + 31) // 32) * 4
    mask = bytearray(row * height)
    for out_y, source_y in enumerate(range(height - 1, -1, -1)):
        for x in range(width):
            if rgba.getpixel((x, source_y))[3] < 16:
                mask[out_y * row + x // 8] |= 0x80 >> (x % 8)
    return struct.pack("<IIIHHIIIIII", 40, width, height * 2, 1, 32, 0, width * height * 4, 0, 0, 0, 0) + xor + mask


def cur_bytes(name, palette, scale=1.0, phase=0):
    role = ROLE_BY_NAME[name]
    blocks = [dib_bytes(render_cursor(name, palette, size, scale, phase)) for size in SIZES]
    offset = 6 + 16 * len(blocks)
    entries = []
    for size, data in zip(SIZES, blocks):
        hotspot_x = round(role["hotspot"][0] * size / CANVAS)
        hotspot_y = round(role["hotspot"][1] * size / CANVAS)
        entries.append(struct.pack("<BBBBHHII", 0 if size == 256 else size, 0 if size == 256 else size, 0, 0,
                                   hotspot_x, hotspot_y, len(data), offset))
        offset += len(data)
    return struct.pack("<HHH", 0, 2, len(blocks)) + b"".join(entries) + b"".join(blocks)


def _chunk(tag, data):
    return tag + struct.pack("<I", len(data)) + data + (b"\0" if len(data) % 2 else b"")


def ani_bytes(name, palette):
    count = int(SYSTEM_ANIMATION["frameCount"])
    frames = [cur_bytes(name, palette, phase=phase) for phase in range(count)]
    frame_rate = int(SYSTEM_ANIMATION["rate"])
    anih = struct.pack("<9I", 36, count, count, CANVAS, CANVAS, 32, 1, frame_rate, 1)
    rate = struct.pack("<" + "I" * count, *([frame_rate] * count))
    fram = b"fram" + b"".join(_chunk(b"icon", frame) for frame in frames)
    body = _chunk(b"anih", anih) + _chunk(b"rate", rate) + _chunk(b"LIST", fram)
    return b"RIFF" + struct.pack("<I", len(body) + 4) + b"ACON" + body


def write_cursor_set(cursor_dir, fill, edge):
    palette = {"fill": tuple(fill[:3]) + (255,), "edge": tuple(edge[:3]) + (255,)}
    cursor_dir = Path(cursor_dir)
    cursor_dir.mkdir(parents=True, exist_ok=True)
    for role in ROLES:
        if role["format"] == "ani":
            (cursor_dir / role["file"]).write_bytes(ani_bytes(role["name"], palette))
        else:
            (cursor_dir / role["file"]).write_bytes(cur_bytes(role["name"], palette))
    return palette


def save_preview(path, palette, include_last=True):
    roles = ROLES if include_last else ROLES[:16]
    preview = Image.new("RGBA", (512, 192), (244, 240, 242, 255))
    for index, role in enumerate(roles):
        image = render_cursor(role["name"], palette, 32)
        preview.alpha_composite(image.resize((64, 64), Image.Resampling.NEAREST), ((index % 8) * 64, (index // 8) * 64))
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    preview.save(path)


def save_application_icon(path, fill, edge):
    size = 256
    supersample = 4
    high = Image.new("RGBA", (size * supersample, size * supersample), (0, 0, 0, 0))
    draw = ImageDraw.Draw(high, "RGBA")
    inset = 8 * supersample
    background = (12, 14, 17, 255)
    ink = tuple(edge[:3]) + (255,)
    draw.rounded_rectangle((inset, inset, size * supersample - inset - 1, size * supersample - inset - 1),
                           radius=48 * supersample, fill=background, outline=(48, 55, 64, 255), width=2 * supersample)
    # A cursor silhouette with three solid edit nodes.  The generous shapes
    # survive ICO downsampling while the node cluster distinguishes the mark
    # from a generic system pointer without relying on fine strokes.
    outer = [(48, 38), (211, 91), (156, 122), (185, 181), (150, 198), (117, 139), (78, 181)]
    inner = [(72, 63), (171, 98), (137, 115), (163, 169), (151, 176), (123, 124), (91, 157)]
    def scaled(points):
        return [(x * supersample, y * supersample) for x, y in points]
    draw.polygon(scaled(outer), fill=ink)
    draw.line(scaled(outer + [outer[0]]), fill=background, width=8 * supersample, joint="curve")
    draw.polygon(scaled(inner), fill=background)
    # Solid diamond anchors read as editable nodes at every requested size.
    for x, y in [(92, 151), (126, 184), (166, 116)]:
        diamond = [(x, y - 10), (x + 10, y), (x, y + 10), (x - 10, y)]
        draw.polygon(scaled(diamond), fill=ink)
    icon = high.resize((size, size), Image.Resampling.LANCZOS)
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    icon.resize((48, 48), Image.Resampling.LANCZOS).save(Path(path).with_name("Pointerworks-mark.png"), optimize=True)
    # DIB entries also decode correctly through .NET Framework Icon.ToBitmap.
    icon.save(path, format="ICO", bitmap_format="bmp", sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])


def colorize_grayscale(image, fill, edge):
    source = image.convert("RGBA")
    fill_rgb, edge_rgb = tuple(fill[:3]), tuple(edge[:3])
    result = Image.new("RGBA", source.size)
    pixels = []
    for r, g, b, alpha in source.get_flattened_data():
        tone = (r + g + b) / 765.0
        rgb = tuple(round(fill_rgb[index] + (edge_rgb[index] - fill_rgb[index]) * tone) for index in range(3))
        pixels.append(rgb + (alpha,))
    result.putdata(pixels)
    return result
