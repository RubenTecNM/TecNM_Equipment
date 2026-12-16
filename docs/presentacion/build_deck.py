"""
Actualiza la presentación "TecNM Assets Management arquitectura y CLI".

Uso:
    tools-venv/Scripts/python docs/presentacion/build_deck.py "<ruta del .pptx original>" "<ruta de salida>"

Qué cambia:
  - Cifras medidas del esquema: 56 tablas, 705 columnas, 212 FK, 34 CHECK, 125 índices, 88 triggers.
  - Permisos por rol: 30 ADMIN, 16 TECNICO, 4 USUARIO_GENERAL.
  - Normalización: la fila obsoleta (manufacturer_id junto a model_id) se sustituye y se explica qué
    dependencias transitivas se eliminaron, con las cifras medidas.
  - Jerarquía: pie de foto que explica qué prueba la captura.
  - Tecsito: manual de 23 secciones (incluye Usuarios) y el camino nuevo con equipo asignado.
  - Diapositiva nueva: "Tecsito cuando tienes un equipo asignado".
No toca las diapositivas 1, 3, 4, 10, 12 y 14.
"""
import sys
from copy import deepcopy

from pptx import Presentation
from pptx.dml.color import RGBColor
from pptx.enum.shapes import MSO_SHAPE
from pptx.enum.text import MSO_ANCHOR, PP_ALIGN
from pptx.oxml.ns import qn
from pptx.util import Inches, Pt

INK = "0B1742"
BLUE = "1E4BE0"
MUTED = "33406B"
PAPER = "F4F6FB"
CARD = "FFFFFE"
BORDER = "D5DCEF"
GREEN = "0A7258"
GREEN_BG = "E3F5EE"
WARN = "9B2C2C"
FONT = "Archivo"
MONO = "Courier New"


# ---------------------------------------------------------------- helpers

def add_text(slide, x, y, w, h, paragraphs, size=12, color=INK, bold=False, font=FONT,
             align=PP_ALIGN.LEFT, anchor=MSO_ANCHOR.TOP, spacing=None):
    box = slide.shapes.add_textbox(Inches(x), Inches(y), Inches(w), Inches(h))
    tf = box.text_frame
    tf.word_wrap = True
    tf.margin_left = tf.margin_right = tf.margin_top = tf.margin_bottom = 0
    tf.vertical_anchor = anchor
    for index, para in enumerate(paragraphs):
        p = tf.paragraphs[0] if index == 0 else tf.add_paragraph()
        p.alignment = align
        if spacing:
            p.line_spacing = spacing
        for text, opt in para:
            r = p.add_run()
            r.text = text
            r.font.size = Pt(opt.get("size", size))
            r.font.bold = opt.get("bold", bold)
            r.font.name = opt.get("font", font)
            r.font.color.rgb = RGBColor.from_string(opt.get("color", color))
    return box


def card(slide, x, y, w, h, fill=CARD, line=BORDER, radius=0.05, shape=MSO_SHAPE.ROUNDED_RECTANGLE):
    sh = slide.shapes.add_shape(shape, Inches(x), Inches(y), Inches(w), Inches(h))
    if shape == MSO_SHAPE.ROUNDED_RECTANGLE:
        sh.adjustments[0] = radius
    sh.fill.solid()
    sh.fill.fore_color.rgb = RGBColor.from_string(fill)
    if line:
        sh.line.color.rgb = RGBColor.from_string(line)
        sh.line.width = Pt(1)
    else:
        sh.line.fill.background()
    sh.shadow.inherit = False
    return sh


def set_run(paragraph, text):
    """Cambia el texto conservando el formato del primer run."""
    runs = paragraph.runs
    if not runs:
        paragraph.text = text
        return
    runs[0].text = text
    for extra in runs[1:]:
        extra._r.getparent().remove(extra._r)


def replace_in_runs(shape, mapping):
    for p in shape.text_frame.paragraphs:
        for r in p.runs:
            if r.text in mapping:
                r.text = mapping[r.text]


def set_cell(cell, text):
    set_run(cell.text_frame.paragraphs[0], text)


def find_shape(slide, name):
    for sh in slide.shapes:
        if sh.name == name:
            return sh
    raise KeyError(f"{name} no existe en la diapositiva")


def copy_background(src_slide, dst_slide):
    src = src_slide._element.find(qn("p:cSld")).find(qn("p:bg"))
    if src is None:
        return
    c_sld = dst_slide._element.find(qn("p:cSld"))
    c_sld.insert(0, deepcopy(src))


# ---------------------------------------------------------------- 1. cifras

def fix_numbers(prs):
    s2 = prs.slides[1]
    replace_in_runs(find_shape(s2, "Text 3"), {"55": "56"})
    replace_in_runs(find_shape(s2, "Text 5"), {"208": "212"})

    s5 = prs.slides[4]
    replace_in_runs(find_shape(s5, "Text 27"), {
        "55": "56", "693": "705", "208": "212", "122": "125", "86": "88",
    })

    s11 = prs.slides[10]
    for sh in s11.shapes:
        if not getattr(sh, "has_table", False) or not sh.has_table:
            continue
        for row in sh.table.rows:
            for cell in row.cells:
                if cell.text_frame.text == "208 FOREIGN KEY":
                    set_cell(cell, "212 FOREIGN KEY")
                elif cell.text_frame.text == "28 CHECK":
                    set_cell(cell, "34 CHECK")

    s13 = prs.slides[12]
    for sh in s13.shapes:
        if not getattr(sh, "has_table", False) or not sh.has_table:
            continue
        for row in sh.table.rows:
            for cell in row.cells:
                text = cell.text_frame.text
                if text == "Administrador (29 permisos)":
                    set_cell(cell, "Administrador (30 permisos)")
                elif text == "Técnico (15)":
                    set_cell(cell, "Técnico (16)")


# ---------------------------------------------------------------- 2. normalización

def fix_normalization(prs):
    s6 = prs.slides[5]
    for sh in s6.shapes:
        if not getattr(sh, "has_table", False) or not sh.has_table:
            continue
        table = sh.table
        set_cell(table.cell(2, 0), "inventory_records.expected_location_id")
        set_cell(table.cell(2, 1), "Dónde debía estar al iniciar el conteo")
        set_cell(table.cell(2, 2), "Foto del momento; puede moverse")

    card(s6, 0.89, 5.12, 11.56, 1.62)
    add_text(s6, 1.09, 5.28, 11.16, 1.34, [
        [("Lo que ya no puede pasar", {"bold": True, "size": 13})],
        [("tipo y fabricante salen del modelo · el total de la compra y la garantía no se copian · "
          "el acta es un documento · el login central vive en user_external_logins",
          {"size": 12, "color": MUTED})],
        [("56 tablas · 705 columnas · 212 FK · 34 CHECK · 0 arreglos · 2 PK compuestas · 3 jsonb",
          {"size": 11.5, "font": MONO, "color": BLUE})],
    ])


# ---------------------------------------------------------------- 3. jerarquía

def fix_hierarchy(prs):
    s7 = prs.slides[6]
    add_text(s7, 5.62, 6.28, 6.82, 0.78, [
        [("La captura es la pantalla real", {"bold": True, "size": 12}),
         (": 4 edificios con profundidades distintas —dos con planta baja y alta, dos de un solo nivel— "
          "y 21 ubicaciones en la misma tabla. Agregar un edificio es una fila nueva: no cambia el "
          "esquema ni el código.", {"size": 11.5, "color": MUTED})],
    ])


# ---------------------------------------------------------------- 4. Tecsito

def fix_assistant(prs):
    s8 = prs.slides[7]
    find_shape(s8, "Text 28").text_frame.paragraphs[0].runs[0].text = (
        "Busca hasta 3 de las 23 secciones del manual —incluida la de Usuarios— y responde solo con ese texto."
    )
    add_text(s8, 0.89, 6.90, 11.56, 0.30, [
        [("Con equipo asignado", {"bold": True, "size": 12}),
         (": «mis equipos» devuelve lo suyo —activo, estado, tickets y técnico— sin pedir permiso extra.",
          {"size": 12, "color": MUTED})],
    ])


# ---------------------------------------------------------------- 5. diapositiva nueva

def add_assigned_asset_slide(prs):
    slide = prs.slides.add_slide(prs.slide_layouts[1])
    for ph in list(slide.placeholders):
        ph._element.getparent().remove(ph._element)
    copy_background(prs.slides[7], slide)

    # Encabezado
    add_text(slide, 0.89, 0.78, 11.9, 0.26,
             [[("INTELIGENCIA ARTIFICIAL", {"bold": True, "size": 12, "color": BLUE})]])
    add_text(slide, 0.89, 1.18, 11.9, 0.52,
             [[("Tecsito cuando tienes un equipo asignado", {"bold": True, "size": 32})]])
    add_text(slide, 0.89, 1.71, 11.9, 0.3,
             [[("El mismo asistente, otro alcance: ve lo suyo y no lo ajeno.",
                {"size": 13, "color": MUTED})]])

    # Flujo en cuatro pasos
    card(slide, 0.89, 2.12, 11.56, 1.42)
    steps = [
        ("1", "La persona pregunta", "«¿cuál es mi equipo?»\n«¿ya lo arreglaron?»"),
        ("2", "Herramienta mis equipos", "solo lo propio: no pide\npermiso extra"),
        ("3", "La API consulta", "activos asignados, su estado\ny sus tickets"),
        ("4", "Respuesta con datos", "equipo, técnico y días\nabierto (sin fechas)"),
    ]
    for i, (num, title, detail) in enumerate(steps):
        x = 1.05 + i * 2.85
        add_text(slide, x, 2.30, 2.55, 0.28,
                 [[(num + "  ", {"bold": True, "size": 12, "color": BLUE}),
                   (title, {"bold": True, "size": 13})]])
        lines = detail.split("\n")
        add_text(slide, x, 2.62, 2.6, 0.75,
                 [[(line, {"size": 11.5, "color": MUTED})] for line in lines], spacing=0.95)

    # Panel USUARIO_GENERAL
    card(slide, 0.89, 3.78, 5.62, 2.40)
    card(slide, 1.07, 3.96, 0.16, 0.16, fill=GREEN, line=None, shape=MSO_SHAPE.OVAL)
    add_text(slide, 1.33, 3.92, 5.0, 0.3,
             [[("USUARIO_GENERAL", {"bold": True, "size": 13, "color": GREEN}),
               ("   alumno, maestro · 4 permisos", {"size": 11.5, "color": MUTED})]])
    user_items = [
        ("✓", "Mis equipos: cuál, dónde y desde cuándo", INK),
        ("✓", "Mis tickets y en qué estado van", INK),
        ("✓", "El técnico asignado a cada ticket", INK),
        ("✓", "Levantar un ticket: la IA prepara el borrador", INK),
        ("✗", "No ve incidentes ni el inventario completo", WARN),
    ]
    add_text(slide, 1.07, 4.36, 5.24, 1.65,
             [[(mark + "  ", {"size": 12, "bold": True, "color": color}),
               (text, {"size": 12, "color": color})] for mark, text, color in user_items],
             spacing=1.5)

    # Panel ADMIN y TECNICO
    card(slide, 6.83, 3.78, 5.62, 2.40)
    card(slide, 7.01, 3.96, 0.16, 0.16, fill="102E8C", line=None, shape=MSO_SHAPE.OVAL)
    add_text(slide, 7.27, 3.92, 5.0, 0.3,
             [[("ADMIN y TECNICO", {"bold": True, "size": 13, "color": "102E8C"}),
               ("   30 y 16 permisos", {"size": 11.5, "color": MUTED})]])
    staff_items = [
        ("✓", "Busca en todo el inventario", INK),
        ("✓", "Incidentes y mantenimientos próximos", INK),
        ("✓", "Tickets por prioridad, técnico o asignados a mí", INK),
        ("✓", "Carga por técnico y estadísticas", INK),
        ("✗", "Nunca crea ni borra: las acciones van por pantalla", WARN),
    ]
    add_text(slide, 7.01, 4.36, 5.24, 1.65,
             [[(mark + "  ", {"size": 12, "bold": True, "color": color}),
               (text, {"size": 12, "color": color})] for mark, text, color in staff_items],
             spacing=1.5)

    add_text(slide, 0.89, 6.36, 11.56, 0.62, [
        [("El rol se resuelve en el servidor", {"bold": True, "size": 12}),
         (": el modelo solo ve las herramientas que ese rol tiene, y los datos que escribe la gente se "
          "limpian antes de entrar al modelo.", {"size": 12, "color": MUTED})],
    ])

    # Mover la diapositiva nueva justo después de "Cómo viaja una pregunta" (índice 9).
    sld_ids = slide.part.package.presentation_part.presentation.slides._sldIdLst
    added = list(sld_ids)[-1]
    sld_ids.remove(added)
    sld_ids.insert(9, added)
    return slide


def main():
    src, dst = sys.argv[1], sys.argv[2]
    prs = Presentation(src)

    fix_numbers(prs)
    fix_normalization(prs)
    fix_hierarchy(prs)
    fix_assistant(prs)
    add_assigned_asset_slide(prs)

    prs.save(dst)
    print("guardado:", dst)
    print("diapositivas:", len(prs.slides))


if __name__ == "__main__":
    main()
