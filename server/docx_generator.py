from __future__ import annotations
from io import BytesIO
from copy import deepcopy
from typing import Any
from docx import Document
from docx.table import Table
from docx.shared import Pt, Inches
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.enum.table import WD_CELL_VERTICAL_ALIGNMENT
from docx.oxml.ns import qn
from PIL import Image, ImageOps
from docx.shared import RGBColor
from docx.oxml import OxmlElement
from decimal import Decimal, InvalidOperation, ROUND_HALF_UP
import re
import unicodedata

def fmt_date(value: str | None) -> str:
    if not value: return ""
    p=str(value)[:10].split("-")
    return f"{p[2]}/{p[1]}/{p[0]}" if len(p)==3 else str(value)

def pct(n:int,d:int):
    return round((n/d)*100,1) if d else None

def fmt_pct(v):
    return "" if v is None else f"{v:.1f}%".replace(".",",")

def classify(v):
    if v is None: return ""
    if v < 60: return "Insatisfatório"
    if v < 75: return "Regular"
    if v < 80: return "Bom"
    return "Excelente"

def clear_paragraph(p):
    for child in list(p._p):
        if child.tag != qn("w:pPr"): p._p.remove(child)

def set_font(run,size=8,bold=False):
    run.font.name="Calibri"
    if run._element.rPr is None: run._element.get_or_add_rPr()
    run._element.rPr.rFonts.set(qn("w:eastAsia"),"Calibri")
    run.font.size=Pt(size)
    run.bold=bold

def set_cell(cell,text:Any,size=8,bold=False,center=False):
    text="" if text is None else str(text)
    p=cell.paragraphs[0] if cell.paragraphs else cell.add_paragraph()
    clear_paragraph(p)
    r=p.add_run(text); set_font(r,size,bold)
    if center: p.alignment=WD_ALIGN_PARAGRAPH.CENTER
    cell.vertical_alignment=WD_CELL_VERTICAL_ALIGNMENT.CENTER
    for p2 in list(cell.paragraphs[1:]):
        p2._element.getparent().remove(p2._element)

def add_row(table,values,size=7.5):
    row=table.add_row()
    for i,v in enumerate(values):
        if i < len(row.cells): set_cell(row.cells[i],v,size)
    return row

def photo_bytes(source):
    return source if isinstance(source,(bytes,bytearray)) else None

def add_photo(cell,data:bytes,caption:str,width=1.75,fixed_frame=False,max_height=None):
    im=ImageOps.exif_transpose(Image.open(BytesIO(data))).convert("RGB")
    if fixed_frame:
        # Fixed canvas prevents photos of different aspect ratios getting distorted,
        # while every report image occupies precisely the same rectangle.
        frame=Image.new("RGB",(1050,750),"white")
        fitted=ImageOps.contain(im,(1030,730),method=Image.Resampling.LANCZOS)
        frame.paste(fitted,((1050-fitted.width)//2,(750-fitted.height)//2))
        im=frame
    else: im.thumbnail((1100,800))
    out=BytesIO(); im.save(out,format="JPEG",quality=85); out.seek(0)
    for p in list(cell.paragraphs):
        p._element.getparent().remove(p._element)
    p=cell.add_paragraph(); p.alignment=WD_ALIGN_PARAGRAPH.CENTER
    if fixed_frame: p.add_run().add_picture(out,width=Inches(width),height=Inches(width*750/1050))
    else:
        # Fit large portrait/landscape images within the available row height,
        # without cropping, stretching or surrounding them with a white frame.
        display_width=min(width,max_height*im.width/im.height) if max_height else width
        p.add_run().add_picture(out,width=Inches(display_width))
    p.paragraph_format.keep_with_next=True
    cap=cell.add_paragraph(); cap.alignment=WD_ALIGN_PARAGRAPH.CENTER if (fixed_frame or max_height) else WD_ALIGN_PARAGRAPH.LEFT
    r=cap.add_run(filled(caption) if fixed_frame else str(caption or "")); set_font(r,7,bold=fixed_frame)
    if fixed_frame: r.font.color.rgb=NAVY

def fill_photos(table,photos,max_photos):
    for idx,item in enumerate(photos[:max_photos]):
        data=photo_bytes(item.get("bytes"))
        if not data: continue
        add_photo(table.cell(idx//3,idx%3),data,f"Foto {idx+1}: {str(item.get('caption') or '').strip()}")

def c_count(a): return sum(1 for x in a if x.get("resultado")=="C")
def nc_count(a): return sum(1 for x in a if x.get("resultado")=="NC")
def na_count(a): return sum(1 for x in a if x.get("resultado")=="NA")

def road(local):
    s=str(local or "").strip()
    m=re.search(r"\bRua\s*([0-9]{1,3})\b",s,re.I)
    return f"Rua {m.group(1).zfill(2)}" if m else s

def generate_rq016(doc,p):
    ex=p["execution"]; a=p.get("answers") or []; f=p.get("findings") or []
    t0,t1,t2,t3,t4,t5,t6=doc.tables
    set_cell(t0.cell(0,1),fmt_date(ex.get("data_avaliacao"))); set_cell(t0.cell(0,3),ex.get("responsavel_nome",""))
    c,nc,na=c_count(a),nc_count(a),na_count(a); note=pct(c,c+nc)
    for i,v in enumerate([c,nc,na,fmt_pct(note),classify(note)]): set_cell(t1.cell(1,i),v,bold=True,center=True)
    bykey={str(x.get("item_key")):x for x in a}
    for rowx in t2.rows[1:]:
        k=rowx.cells[0].text.strip()
        if k.isdigit() and k in bykey: set_cell(rowx.cells[2],bykey[k].get("resultado",""),bold=True,center=True)
    for i,x in enumerate(f,1): add_row(t3,[i,x.get("descricao_tecnica") or x.get("descricao_original",""),x.get("acao_corretiva",""),x.get("responsavel",""),fmt_date(x.get("prazo")),x.get("status","Pendente")])
    for i,x in enumerate(p.get("previous") or [],1): add_row(t4,[i,x.get("descricao",""),fmt_date(x.get("aberta_em")),x.get("situacao",""),x.get("status","")])
    fill_photos(t5,p.get("photos") or [],18)
    set_cell(t6.cell(1,0),ex.get("responsavel_nome","")); set_cell(t6.cell(1,1),ex.get("validado_por","")); set_cell(t6.cell(1,2),fmt_date(ex.get("data_validacao")))

def generate_rq016b(doc,p):
    ex=p["execution"]; a=p.get("answers") or []; f=p.get("findings") or []
    t0,t1,_,_,_,t5,t6,t7=doc.tables
    set_cell(t0.cell(0,1),fmt_date(ex.get("data_avaliacao"))); set_cell(t0.cell(0,3),ex.get("mes_referencia",""))
    set_cell(t0.cell(1,1),ex.get("responsavel_nome",""))
    locs=sorted({str(x.get("local_ref") or "").strip() for x in a if x.get("local_ref")}); set_cell(t0.cell(1,3),", ".join(locs),7.5)
    def area(k):
        k=str(k or "")
        return "Ruas" if k.startswith("R") else "Checkouts" if k.startswith("C") else "Docas" if k.startswith("D") else ""
    areas={x:[] for x in ["Ruas","Checkouts","Docas"]}
    for x in a:
        ar=area(x.get("item_key"))
        if ar: areas[ar].append(x)
    def score(items):
        c=sum(1 for x in items if x.get("resultado")=="C"); nc=sum(1 for x in items if x.get("resultado")=="NC")
        return pct(c,c+nc)
    total=score(a)
    vals=[fmt_pct(total),fmt_pct(score(areas["Ruas"])),fmt_pct(score(areas["Checkouts"])),fmt_pct(score(areas["Docas"])),classify(total)]
    for i,v in enumerate(vals): set_cell(t1.cell(1,i),v,bold=True,center=True)
    byloc={}
    for x in a: byloc.setdefault(x.get("local_ref",""),[]).append(x)
    for loc,items in sorted(byloc.items()):
        ncs=[str(x.get("item_key")) for x in items if x.get("resultado")=="NC"]
        obs="; ".join([str(x.get("observacao") or "") for x in items if x.get("resultado")=="NC" and x.get("observacao")])[:260]
        add_row(t5,[area(items[0].get("item_key")) if items else "",loc,fmt_pct(score(items)),", ".join(ncs),obs])
    for x in f: add_row(t6,[x.get("local_ref") or x.get("endereco",""),x.get("descricao_tecnica") or x.get("descricao_original",""),x.get("acao_corretiva",""),x.get("responsavel",""),fmt_date(x.get("prazo")),x.get("status","Pendente")])
    set_cell(t7.cell(1,0),ex.get("responsavel_nome","")); set_cell(t7.cell(1,1),ex.get("validado_por","")); set_cell(t7.cell(1,2),fmt_date(ex.get("data_validacao")))

def generate_rq015(doc,p):
    ex=p["execution"]; a=p.get("answers") or []; f=p.get("findings") or []
    t0,t1,_,_,t4,t5,t6,t7,t8,t9=doc.tables
    set_cell(t0.cell(0,1),fmt_date(ex.get("data_avaliacao"))); set_cell(t0.cell(0,3),ex.get("mes_referencia",""))
    set_cell(t0.cell(1,1),ex.get("responsavel_nome","")); set_cell(t0.cell(1,3),ex.get("documento_vinculado",""))
    roads=sorted({road(x.get("local_ref")) for x in a if x.get("local_ref")} | {road(x.get("local_ref")) for x in f if x.get("local_ref")})
    risks={"verde":0,"amarelo":0,"vermelho":0}
    for x in f:
        r=str(x.get("risco") or "").lower()
        if r in risks: risks[r]+=1
    for i,v in enumerate([len(roads),len(f),risks["verde"],risks["amarelo"],risks["vermelho"],risks["vermelho"]]): set_cell(t1.cell(1,i),v,bold=True,center=True)
    byroad={r:[] for r in roads}
    for x in a:
        r=road(x.get("local_ref"))
        if r: byroad.setdefault(r,[]).append(x)
    for r in roads:
        aa=byroad.get(r,[]); ncs=[x for x in aa if x.get("resultado")=="NC"]
        result="Não conforme" if ncs else ("Conforme" if aa else "")
        count=sum(1 for x in f if road(x.get("local_ref"))==r)
        obs="; ".join([str(x.get("observacao") or "") for x in ncs if x.get("observacao")])[:300]
        add_row(t4,[r,result,count,obs])
    for i,x in enumerate(f,1):
        add_row(t5,[i,x.get("endereco") or x.get("local_ref",""),", ".join(x.get("criterios") or []),x.get("descricao_tecnica") or x.get("descricao_original",""),str(x.get("risco") or "").capitalize(),x.get("acao_imediata",""),x.get("status","Pendente")])
        if x.get("acao_corretiva") or x.get("responsavel") or x.get("prazo"):
            meta=x.get("metadata") or {}
            add_row(t6,[i,x.get("acao_corretiva",""),x.get("responsavel",""),fmt_date(x.get("prazo")),meta.get("os_rq030",""),meta.get("conclusao","")])
    for x in p.get("previous") or []: add_row(t7,[x.get("endereco",""),x.get("descricao",""),fmt_date(x.get("aberta_em")),x.get("situacao",""),x.get("status","")])
    fill_photos(t8,p.get("photos") or [],24)
    set_cell(t9.cell(1,0),ex.get("responsavel_nome","")); set_cell(t9.cell(1,1),ex.get("validado_por","")); set_cell(t9.cell(1,2),fmt_date(ex.get("data_validacao")))

def generate_rq014(doc,p):
    ex=p["execution"]; f=p.get("findings") or []; objects=p.get("objects") or []
    t0,t1,_,t3,_,t5,t6,t7,t8,t9=doc.tables
    set_cell(t0.cell(0,1),fmt_date(ex.get("data_avaliacao"))); set_cell(t0.cell(0,3),ex.get("mes_referencia",""))
    set_cell(t0.cell(1,1),ex.get("responsavel_nome","")); set_cell(t0.cell(1,3),ex.get("documento_vinculado",""))
    lib=sum(1 for x in objects if str(x.get("status") or "").lower()=="liberado"); pend=sum(1 for x in objects if str(x.get("status") or "").lower()=="pendente"); bloq=sum(1 for x in objects if str(x.get("status") or "").lower()=="bloqueado")
    for i,v in enumerate([len(objects),lib,pend,bloq,fmt_pct(pct(lib,len(objects)))]): set_cell(t1.cell(1,i),v,bold=True,center=True)
    ext=[x for x in objects if x.get("objeto_tipo")=="extintor"]; hid=[x for x in objects if x.get("objeto_tipo")=="hidrante"]
    for i,x in enumerate(ext,1):
        d=x.get("dados") or {}; add_row(t3,[i,x.get("identificacao",""),x.get("local_ref",""),d.get("tipo_capacidade",""),d.get("recarga_ate",""),d.get("hidro_ate",""),", ".join(x.get("criterios_nc") or []),str(x.get("status") or "").capitalize(),d.get("os_rq030","")])
    for i,x in enumerate(hid,1):
        d=x.get("dados") or {}; add_row(t5,[i,x.get("identificacao",""),x.get("local_ref",""),d.get("mangueira",""),", ".join(x.get("criterios_nc") or []),str(x.get("status") or "").capitalize(),d.get("os_rq030","")])
    for x in f:
        meta=x.get("metadata") or {}; add_row(t6,[x.get("endereco") or x.get("local_ref",""),x.get("descricao_tecnica") or x.get("descricao_original",""),x.get("acao_corretiva",""),x.get("responsavel",""),fmt_date(x.get("prazo")),meta.get("os_rq030",""),x.get("status","Pendente")])
    for x in p.get("previous") or []: add_row(t7,[x.get("item",""),x.get("descricao",""),fmt_date(x.get("aberta_em")),x.get("situacao",""),x.get("status","")])
    fill_photos(t8,p.get("photos") or [],18)
    set_cell(t9.cell(1,0),ex.get("responsavel_nome","")); set_cell(t9.cell(1,1),ex.get("validado_por","")); set_cell(t9.cell(1,2),fmt_date(ex.get("data_validacao")))

def generate(template_bytes:bytes,payload:dict)->bytes:
    doc=Document(BytesIO(template_bytes)); rq=payload["execution"]["rq_code"]
    {"RQ014":generate_rq014,"RQ015":generate_rq015,"RQ016":generate_rq016,"RQ016B":generate_rq016b}[rq](doc,payload)
    out=BytesIO(); doc.save(out); return out.getvalue()

MONTHS=["JANEIRO","FEVEREIRO","MARÇO","ABRIL","MAIO","JUNHO","JULHO","AGOSTO","SETEMBRO","OUTUBRO","NOVEMBRO","DEZEMBRO"]
def file_name(rq:str,date_raw:str)->str:
    from datetime import date
    d=date.fromisoformat(str(date_raw)[:10]); month=MONTHS[d.month-1]
    if rq=="RQ014": return f"RQ 014 - {month}.{d.year}.docx"
    if rq=="RQ015": return f"RQ 015 - {month}.docx"
    if rq=="RQ016": return f"RQ 016 - Avaliação 5S {d.day:02d}.{d.month:02d}.{d.year}.docx"
    return f"Avaliação Pré Avaliação 5S - {month.capitalize()}.{d.year}.docx"


def _norm(value):
    return re.sub(r"\s+"," ",str(value or "")).strip().lower()

def _mark_choice(text, choice):
    raw=str(text or "")
    labels={
        "I":"Nível I","II":"Nível II","III":"Nível III",
        "S1":"Especial S1","S2":"Especial S2","S3":"Especial S3","S4":"Especial S4",
        "aprovado":"APROVADO","reprovado":"REPROVADO",
    }
    target=labels.get(str(choice),str(choice))
    def repl(m):
        label=m.group(2)
        return f"( X ) {label}" if _norm(label)==_norm(target) else f"(   ) {label}"
    return re.sub(r"\(\s*[xX]?\s*\)\s*([^()]+?)(?=(?:\s*\(\s*[xX]?\s*\))|$)",lambda m: repl(type("M",(),{"group":lambda self,n: m.group(0) if n==0 else (None if n==1 else m.group(1))})()),raw)

def _fill_choice_text(raw, selected):
    raw=str(raw or "")
    candidates=["Nível I","Nível II","Nível III","Especial S1","Especial S2","Especial S3","Especial S4","APROVADO","REPROVADO"]
    out=raw
    for label in candidates:
        if label.lower() not in out.lower():
            continue
        pattern=re.compile(r"\(\s*[xX]?\s*\)\s*"+re.escape(label),re.I)
        out=pattern.sub(("( X ) " if _norm(label)==_norm(selected) else "(   ) ")+label,out)
    return out

def _first(payload,key,default=""):
    v=payload.get(key,default)
    return "" if v is None else str(v)


NAVY=RGBColor(21,58,93)
HIGHLIGHT_FILL="DDEBF7"
EMPTY="–"

def filled(value):
    if value is None or str(value).strip()=="": return EMPTY
    return str(value).strip()

def whole_number(value):
    """Operational quantities are whole units; preserve decimals only for dimensions/capacity."""
    if value is None or str(value).strip()=="": return EMPTY
    try:
        if isinstance(value,str):
            raw=value.strip().replace(" ","")
            if "," in raw and "." in raw:
                raw=raw.replace(".","").replace(",",".")
            elif "," in raw:
                raw=raw.replace(",",".")
        else: raw=str(value)
        d=Decimal(raw)
        if not d.is_finite(): return EMPTY
        return str(int(d.quantize(Decimal("1"),rounding=ROUND_HALF_UP)))
    except (InvalidOperation, ValueError):
        return filled(value)

def fst_code(value):
    raw=str(value or "").strip().upper()
    if not raw: return EMPTY
    raw=re.sub(r"\s+","",raw)
    return raw if raw.startswith("FST") else "FST"+raw

def consolidated_report_filename(it_code:str,process_code:str,issued_on)->str:
    """Padrão SGQ: IT001- FST26125 - 09-11-2026.docx (data de emissão local)."""
    it=re.sub(r"[^A-Za-z0-9]","",str(it_code or "")).upper()
    if not it.startswith("IT") or not re.fullmatch(r"IT[0-9]+[A-Z]?",it):
        raise ValueError("Código da IT ausente ou inválido para nomear o laudo.")
    fst=fst_code(process_code)
    if fst=="–" or not re.fullmatch(r"FST[0-9]+(?:-[A-Z])?",fst):
        raise ValueError("Código FST ausente ou inválido para nomear o laudo.")
    return f"{it}- {fst} - {issued_on.strftime('%d-%m-%Y')}.docx"


def subprocess_fst_code(process:dict,group:dict)->str:
    """Identificação operacional sempre vinculada ao subprocesso, nunca ao FST pai isolado."""
    parent=fst_code((process or {}).get("codigo"))
    suffix=str((group or {}).get("subprocesso_codigo") or "").strip().lstrip("-")
    if not suffix or parent==EMPTY:return parent
    if parent.upper().endswith("-"+suffix.upper()):return parent
    return parent.rsplit("-",1)[0]+"-"+suffix if "-" in parent else parent+"-"+suffix


def inspection_cell(cell,value,size=8,center=False,whole=False):
    """Rendered inspection data is navy and bold; template labels keep their own style."""
    text=whole_number(value) if whole else filled(value)
    set_cell(cell,text,size=size,bold=True,center=center)
    for p in cell.paragraphs:
        for run in p.runs:
            run.font.color.rgb=NAVY
    return cell

def labeled_cell(cell,label,value,size=7.5):
    # Keep fixed template labels black; style only data supplied by SGQ.
    p=cell.paragraphs[0] if cell.paragraphs else cell.add_paragraph()
    clear_paragraph(p)
    prefix=str(label)+(". " if str(label).isdigit() else ": ")
    fixed=p.add_run(prefix);set_font(fixed,size)
    content=p.add_run(filled(value));set_font(content,size,bold=True);content.font.color.rgb=NAVY
    for extra in list(cell.paragraphs[1:]):extra._element.getparent().remove(extra._element)

def choice_cell(cell,selected,size=8):
    """Only the user-selected mark is blue; the official text remains black."""
    raw=_fill_choice_text(cell.text,selected)
    p=cell.paragraphs[0] if cell.paragraphs else cell.add_paragraph()
    clear_paragraph(p)
    segments=re.split(r"(\( X \))",raw)
    for segment in segments:
        if not segment:continue
        run=p.add_run(segment)
        set_font(run,size,bold=(segment=="( X )"))
        if segment=="( X )":run.font.color.rgb=NAVY
    for extra in list(cell.paragraphs[1:]):extra._element.getparent().remove(extra._element)

def mark_cell(cell,fill=HIGHLIGHT_FILL):
    # Highlight the chosen sampling row without recoloring preprinted template text.
    tcPr=cell._tc.get_or_add_tcPr()
    shd=tcPr.find(qn("w:shd"))
    if shd is None:
        shd=OxmlElement("w:shd")
        tcPr.append(shd)
    shd.set(qn("w:fill"),fill)

def _numeric_ranges(text):
    text=str(text or "").replace("\u00a0"," ")
    values=[]
    integer=r"(?:\d{1,3}(?:[., ]\d{3})+|\d{1,9})"
    pattern=rf"(?<!\d)({integer})\s*(?:a|até|ate|[-–—])\s*({integer})(?!\d)"
    for m in re.finditer(pattern,text,re.I):
        a,b=int(re.sub(r"[., ]","",m.group(1))),int(re.sub(r"[., ]","",m.group(2)))
        if a<=b: values.append((a,b))
    return values

def _contains_number(celltext,value):
    if value is None or str(value).strip()=="": return False
    try: n=int(Decimal(str(value)))
    except (InvalidOperation,ValueError): return False
    return any(a<=n<=b for a,b in _numeric_ranges(celltext)) or bool(re.search(r"(?<!\d)"+re.escape(str(n))+r"(?!\d)",str(celltext)))

def _range_matches(celltext,value):
    if value is None: return False
    try: n=int(Decimal(str(value)))
    except (InvalidOperation,ValueError): return False
    raw=str(celltext or "")
    ranges=_numeric_ranges(raw)
    if ranges:return any(a<=n<=b for a,b in ranges)
    maximum=re.search(r"\bat[eé]\s+(\d[\d., ]*)",raw,re.I)
    if maximum and n<=int(re.sub(r"[., ]","",maximum.group(1))):return True
    minimum=re.search(r"\b(\d[\d., ]*)\s+(?:ou mais|em diante)",raw,re.I)
    if minimum and n>=int(re.sub(r"[., ]","",minimum.group(1))):return True
    return False

def emphasize_sampling_tables(doc,inspection):
    """Highlight the selected range, respecting vertical versus horizontal tables."""
    lot=inspection.get("tamanho_lote")
    code=str(inspection.get("codigo_amostragem") or "").strip().upper()
    boxes=inspection.get("caixas_recebidas")
    if boxes is None: boxes=inspection.get("total_caixas_recebidas")
    for table in doc.tables:
        lines=[" | ".join(_norm(c.text) for c in row.cells) for row in table.rows]
        scope=unicodedata.normalize("NFKD"," ".join(lines[:min(len(lines),5)]))
        scope="".join(ch for ch in scope if not unicodedata.combining(ch))
        is_lot=("tamanho do lote" in scope or "tamanho lote" in scope) and (
            "codigo" in scope or "amostr" in scope or "inspec" in scope)
        is_boxes=("caixas recebidas" in scope and
                  ("caixas a avaliar" in scope or "caixas para avaliar" in scope or
                   "caixas avaliadas" in scope or "caixas a inspecionar" in scope))
        if is_lot and lot is not None:
            level=str(inspection.get("nivel_inspecao") or "I").strip().upper()
            for row in table.rows:
                if not any(_range_matches(c.text,lot) for c in row.cells):continue
                # Quadro NQA 1,5%: lote + 3 colunas do nível escolhido.
                # Nível I = lote,código,amostra,Ac/Re; nível II = lote + colunas 5,6,7.
                if len(row.cells)>=7 and level in ("I","II"):
                    selected=[0,1,2,3] if level=="I" else [0,4,5,6]
                else:
                    selected=list(range(len(row.cells)))
                for index in selected:
                    mark_cell(row.cells[index])
                break
        if not is_boxes or boxes is None: continue
        # Official horizontal 2-row matrix: header = received-box ranges,
        # second row = required sample. Mark ONLY the matching vertical column.
        if len(table.rows)==2 and len(table.columns)>2 and (
            "caixas recebidas" in _norm(table.cell(0,0).text) and
            "caixas a avaliar" in _norm(table.cell(1,0).text)):
            for col in range(1,len(table.columns)):
                header=table.cell(0,col).text.strip()
                if _range_matches(header,boxes) or (
                    re.fullmatch(r"\d+",header) and _contains_number(header,boxes)):
                    mark_cell(table.cell(0,col),"BED9EF")
                    mark_cell(table.cell(1,col),"BED9EF")
                    break
            continue
        # Vertical reference matrix: one range per row, two columns.
        if len(table.columns)==2 and _norm(table.cell(0,0).text).startswith("caixas recebidas"):
            for row in table.rows[1:]:
                if _range_matches(row.cells[0].text,boxes):
                    for cell in row.cells: mark_cell(cell)
                    break
        # Summary fields (e.g. 'Caixas avaliadas: 10') are intentionally neutral.


def format_dimensional_mean(value:Decimal|None) -> str:
    if value is None:
        return "—"
    return format(value.quantize(Decimal("0.001"),rounding=ROUND_HALF_UP).normalize(),"f").replace(".",",")


def dimensional_evaluations(items:list[dict], params:list[dict], configurations:list[dict],
                            measurements:list[dict]) -> list[dict]:
    """Regra SGQ: 10 medições por item/parâmetro; sem tolerância aprovada, aprovar pela média.
    O modo de aprovação não afirma conformidade individual com limites inexistentes.
    """
    configs={(str(c.get("processo_item_id")),str(c.get("parametro_id"))):c for c in configurations}
    reading_map={}
    for r in measurements:
        item_id=str(r.get("processo_item_id"))
        param_id=str(r.get("parametro_id"))
        try:
            seq=int(r.get("sequencia_amostra"))
            value=Decimal(str(r.get("valor")).replace(",","."))
        except (TypeError,ValueError,InvalidOperation):
            continue
        if 1<=seq<=10 and value.is_finite():
            reading_map.setdefault((item_id,param_id),{})[seq]=value

    results=[]
    for item in items:
        item_id=str(item.get("id") or "")
        product=item.get("produto") or item.get("produtos") or {}
        sku=product.get("sku") or item.get("codigo_cliente") or item_id[:8]
        if not item_id:
            continue
        for param in params:
            param_id=str(param.get("id"))
            cfg=configs.get((item_id,param_id),{})
            values=reading_map.get((item_id,param_id),{})
            average=sum(values.values(),Decimal(0))/Decimal(len(values)) if values else None
            min_raw=cfg.get("minimo_aceitavel")
            max_raw=cfg.get("maximo_aceitavel")
            minimum=Decimal(str(min_raw)) if min_raw is not None else None
            maximum=Decimal(str(max_raw)) if max_raw is not None else None
            if cfg.get("nao_aplicavel") is True:
                status="nao_aplicavel"
            elif len(values)<10:
                status="pendente"
            elif minimum is None and maximum is None:
                status="aprovado_media"
            elif any((minimum is not None and val<minimum) or
                     (maximum is not None and val>maximum) for val in values.values()):
                status="reprovado"
            else:
                status="aprovado"
            results.append({
                "item_id":item_id,"sku":sku,"parametro_id":param_id,
                "parametro":param.get("nome") or param_id,
                "unidade":cfg.get("unidade") or param.get("unidade") or "",
                "quantidade":len(values),"media":average,
                "limite_minimo":minimum,"limite_maximo":maximum,
                "status":status
            })
    return results


def canonical_dimension_label(value:Any)->str:
    normalized=unicodedata.normalize("NFKD",str(value or ""))
    return re.sub(r"[^a-z0-9]+","",normalized.encode("ascii","ignore").decode().lower())


def fill_dimensional_table_for_item(table, item:dict, params:list[dict],
                                    configs:list[dict], readings:list[dict])->int:
    """Usa o quadro oficial da IT para um único SKU; remove somente parâmetros sem análise."""
    item_id=str(item.get("id") or "")
    product=item.get("produto") or {}
    sku=str(product.get("sku") or item.get("codigo_cliente") or item_id)
    description=str(product.get("nome") or "").strip()
    param_by_name={canonical_dimension_label(p.get("nome")):p for p in params}
    config_by_id={str(c.get("parametro_id")):c for c in configs
                  if str(c.get("processo_item_id"))==item_id}
    measures={}
    for reading in readings:
        if str(reading.get("processo_item_id"))!=item_id:continue
        measures.setdefault(str(reading.get("parametro_id")),[]).append(reading)
    for values in measures.values():
        values.sort(key=lambda row:int(row.get("sequencia_amostra") or 0))
    kept=0
    index=0
    while index<len(table.rows):
        row=table.rows[index]
        label=canonical_dimension_label(row.cells[0].text) if row.cells else ""
        if label=="componentesku":
            if len(row.cells)>=2:
                inspection_cell(row.cells[1],sku+(" — "+description if description else ""),8)
            index+=1
            continue
        param=param_by_name.get(label)
        # Parâmetros da ficha usam um cabeçalho e duas linhas com as dez amostras.
        is_measurement_heading=(len(row.cells)>=4 and any(
            "equipamento" in canonical_dimension_label(cell.text)
            for cell in row.cells[1:]))
        if not param and not is_measurement_heading:
            index+=1
            continue
        param_id=str(param.get("id")) if param else ""
        cfg=config_by_id.get(param_id,{})
        values=measures.get(param_id,[])
        active=(param is not None and cfg.get("nao_aplicavel") is not True
                and any(v.get("valor") is not None for v in values))
        if not active:
            # Remover cabeçalho + amostras (não apenas limpar o valor):
            # sem esse corte, a folha fica com dezenas de linhas vazias.
            for original in list(table.rows[index:min(index+3,len(table.rows))]):
                original._tr.getparent().remove(original._tr)
            continue
        if len(row.cells)>1:
            label_text=row.cells[1].text.split(":")[0].strip()
            labeled_cell(row.cells[1],label_text,cfg.get("equipamento"),7.5)
        if len(row.cells)>2:
            label_text=row.cells[2].text.split(":")[0].strip()
            labeled_cell(row.cells[2],label_text,cfg.get("codigo_equipamento"),7.5)
        if len(row.cells)>3:
            label_text=row.cells[3].text.split(":")[0].strip()
            labeled_cell(row.cells[3],label_text,cfg.get("especificacao_desvio") or "",7.5)
        for sample_row in table.rows[index+1:min(index+3,len(table.rows))]:
            for cell in sample_row.cells:
                found=re.match(r"\s*(\d+)\.",cell.text)
                if not found:continue
                seq=int(found.group(1))
                matched=next((v for v in values
                              if int(v.get("sequencia_amostra") or 0)==seq),None)
                if matched is None:continue
                unit=matched.get("unidade") or cfg.get("unidade") or param.get("unidade") or ""
                labeled_cell(cell,str(seq),f'{filled(matched.get("valor"))} {unit}'.strip(),7.5)
        kept+=1
        index+=3
    return kept


def apply_dimensional_result(table,item:dict,params:list[dict],
                             configs:list[dict],readings:list[dict])->None:
    evaluation=dimensional_evaluations([item],params,configs,readings)
    included=[row for row in evaluation
              if row["status"]!="nao_aplicavel" and row["quantidade"]>0]
    if not included:decision=""
    elif any(row["status"]=="reprovado" for row in included):decision="REPROVADO"
    elif all(row["status"] in ("aprovado","aprovado_media") for row in included):
        decision="APROVADO"
    else:decision=""
    for row in table.rows:
        if row.cells and canonical_dimension_label(row.cells[0].text)=="resultadodimensional":
            for cell in row.cells[1:]:
                choice_cell(cell,decision,8)


def _keep_dimensional_result_with_measurements(clones, doc) -> None:
    """Vincula a última tabela medida ao resultado de seu SKU (sem ligar ao SKU seguinte)."""
    result_index=next((idx for idx,node in enumerate(clones)
        if node is not None and node.tag==qn("w:tbl")
        and "resultadodimensional" in canonical_dimension_label(
            " ".join(t.text or "" for t in node.iter(qn("w:t"))))),None)
    if result_index is None:return
    result_table=Table(clones[result_index],doc._body)
    for row in result_table.rows:
        trPr=row._tr.get_or_add_trPr()
        if trPr.find(qn("w:cantSplit")) is None:
            trPr.append(OxmlElement("w:cantSplit"))
        for cell in row.cells:
            for paragraph in cell.paragraphs:
                paragraph.paragraph_format.page_break_before=False
                paragraph.paragraph_format.keep_together=True
                paragraph.paragraph_format.keep_with_next=False
    # A IT usa tabelas separadas para as amostras e a linha de resultado.
    # keepNext nas últimas medições impede o Word de deixar só o resultado na página seguinte.
    last_measurement=next((node for node in reversed(clones[:result_index])
        if node is not None and node.tag==qn("w:tbl")
        and any(re.search(r"(?<!\d)10\.",(t.text or ""))
                for t in node.iter(qn("w:t")))),None)
    if last_measurement is not None:
        table=Table(last_measurement,doc._body)
        for row in table.rows:
            trPr=row._tr.get_or_add_trPr()
            if trPr.find(qn("w:cantSplit")) is None:
                trPr.append(OxmlElement("w:cantSplit"))
            for cell in row.cells:
                for paragraph in cell.paragraphs:
                    paragraph.paragraph_format.keep_with_next=True


def _dimension_group_separator(doc, before) -> None:
    """Espaço claro entre SKUs, sem manter o resultado vinculado ao próximo componente."""
    spacer=doc.add_paragraph()
    spacer.paragraph_format.space_after=Pt(8)
    spacer.paragraph_format.keep_with_next=False
    spacer.paragraph_format.page_break_before=False
    before.addprevious(spacer._p)


def render_dimension_tables_by_sku(doc,items:list[dict],params:list[dict],
                                   configs:list[dict],readings:list[dict])->None:
    """Repete os blocos oficiais da IT para cada SKU medido, sem linhas/tabelas NA.
    No IT001, cabeçalho, componente, parâmetros e resultado são tabelas separadas.
    """
    body=doc._element.body
    nodes=list(body)
    def node_text(element):
        return canonical_dimension_label(" ".join(t.text or "" for t in element.iter(qn("w:t"))))
    start=next((i for i,node in enumerate(nodes)
                if "analisesdimensionais" in node_text(node)),None)
    if start is None:return
    end=next((i for i in range(start,len(nodes))
              if "resultadodimensional" in node_text(nodes[i])),None)
    if end is None:return
    source_nodes=nodes[start:end+1]
    original_first=source_nodes[0]
    for item in items:
        item_id=str(item.get("id") or "")
        if not item_id:continue
        valid_params={str(p.get("id")) for p in params}
        active_readings=[r for r in readings if str(r.get("processo_item_id"))==item_id
                         and str(r.get("parametro_id")) in valid_params
                         and r.get("valor") is not None
                         and not any(str(c.get("processo_item_id"))==item_id
                                     and str(c.get("parametro_id"))==str(r.get("parametro_id"))
                                     and c.get("nao_aplicavel") is True for c in configs)]
        if not active_readings:continue
        sku=str((item.get("produto") or {}).get("sku") or item.get("codigo_cliente") or item_id)
        description=str((item.get("produto") or {}).get("nome") or "").strip()
        clones=[deepcopy(node) for node in source_nodes]
        for cloned in clones:
            if cloned.tag!=qn("w:tbl"):continue
            table=Table(cloned,doc._body)
            if not table.rows:continue
            first_label=canonical_dimension_label(table.rows[0].cells[0].text)
            if first_label=="componentesku":
                if len(table.rows[0].cells)>=2:
                    inspection_cell(table.rows[0].cells[1],
                                    sku+(" — "+description if description else ""),8)
            elif first_label=="resultadodimensional":
                apply_dimensional_result(table,item,params,configs,readings)
            elif "analisesdimensionais" in node_text(cloned):
                # Preserve o cabeçalho da ficha para cada componente.
                pass
            else:
                is_parameter=any(
                    canonical_dimension_label(row.cells[0].text) in
                    {canonical_dimension_label(p.get("nome")) for p in params}
                    or (len(row.cells)>=4 and any(
                        "equipamento" in canonical_dimension_label(c.text)
                        for c in row.cells[1:]))
                    for row in table.rows)
                if is_parameter:
                    # O parâmetro pode ocupar um quadro completo de três linhas.
                    # Se não houver medições, retirar o quadro inteiro.
                    if fill_dimensional_table_for_item(table,item,params,configs,readings)==0:
                        cloned.getparent().remove(cloned) if cloned.getparent() is not None else None
                        clones[clones.index(cloned)]=None
        # Elimina os parágrafos vazios que separavam o resultado das últimas medições.
        clones=[None if node is not None and node.tag==qn("w:p")
                and not "".join(t.text or "" for t in node.iter(qn("w:t"))).strip()
                and not any(True for _ in node.iter(qn("w:drawing")))
                else node for node in clones]
        _keep_dimensional_result_with_measurements(clones,doc)
        for cloned in clones:
            if cloned is not None:original_first.addprevious(cloned)
        _dimension_group_separator(doc,original_first)
    for original in source_nodes:
        if original.getparent() is not None:
            original.getparent().remove(original)



def _photo_heading_and_breaks(doc, title_table) -> None:
    """Troca quebras manuais que antecedem FOTOS por uma única quebra antes do título.
    Word pode produzir uma página totalmente vazia se uma tabela já encerrou a página.
    """
    if title_table is None:return
    title_node=title_table._tbl
    previous=title_node.getprevious()
    while previous is not None and previous.tag==qn("w:p"):
        text="".join(node.text or "" for node in previous.iter(qn("w:t"))).strip()
        if text or any(True for _ in previous.iter(qn("w:drawing"))):
            break
        if any(True for _ in previous.iter(qn("w:sectPr"))):
            break
        before=previous.getprevious()
        previous.getparent().remove(previous)
        previous=before
    for row in title_table.rows[:1]:
        for cell in row.cells:
            for paragraph in cell.paragraphs[:1]:
                paragraph.paragraph_format.page_break_before=True
                paragraph.paragraph_format.keep_with_next=True


def _configure_photo_grid(table) -> None:
    """Grade e imagens uniformes em todos os subprocessos, sem fragmentar uma foto."""
    table.autofit=False
    for column in table.columns:
        column.width=Inches(2.17)
    for row in table.rows:
        for cell in row.cells:
            cell.width=Inches(2.17)
            cell.vertical_alignment=WD_CELL_VERTICAL_ALIGNMENT.CENTER
        trPr=row._tr.get_or_add_trPr()
        if trPr.find(qn("w:cantSplit")) is None:
            trPr.append(OxmlElement("w:cantSplit"))


def generate_inspection(template_bytes:bytes,payload:dict)->bytes:
    doc=Document(BytesIO(template_bytes))
    inspection=payload.get("inspection") or {}
    process=payload.get("process") or {}
    group=payload.get("group") or {}
    items=payload.get("items") or []
    checks=payload.get("checklist") or []
    check_results=payload.get("check_results") or []
    dim_params=payload.get("dim_params") or []
    dim_configs=payload.get("dim_configs") or []
    dim_results=payload.get("dim_results") or []
    photos=payload.get("photos") or []
    inspector=payload.get("inspector_name") or ""

    first_item=items[0] if items else {}
    product=first_item.get("produto") or {}
    all_skus=list(dict.fromkeys(str((item.get("produto") or {}).get("sku") or item.get("codigo_cliente") or "").strip()
        for item in items if str((item.get("produto") or {}).get("sku") or item.get("codigo_cliente") or "").strip()))
    grouped={}
    for item in items:
        sku=str((item.get("produto") or {}).get("sku") or item.get("codigo_cliente") or "SEM-SKU").strip()
        grouped.setdefault(sku,[]).append(item)
    multi_sku=len(grouped)>1

    def sku_values(field,mode="sum"):
        if len(items)<=1:
            return whole_number(first_item.get(field))
        lines=[]
        for sku,records in grouped.items():
            values=[item[field] for item in records if item.get(field) is not None
                    and str(item[field]).strip()!=""]
            if mode=="distinct":
                result=" / ".join(dict.fromkeys(whole_number(v) for v in values)) or EMPTY
            else:
                numbers=[]
                for value in values:
                    try: numbers.append(Decimal(str(value).replace(",", ".")))
                    except InvalidOperation: pass
                result=whole_number(sum(numbers)) if numbers else EMPTY
            lines.append(f"{sku} — {result}" if multi_sku else result)
        return "\n".join(lines)

    def sku_text(field):
        # Lot identifiers are text. Preserve leading zeroes, order and missing values.
        lines=[]
        for sku,records in grouped.items():
            values=" / ".join(dict.fromkeys(filled(item.get(field)) for item in records))
            lines.append(f"{sku} — {values}" if multi_sku else values)
        return "\n".join(lines)

    def sku_descriptions():
        if not multi_sku: return product.get("nome") or ""
        return "\n".join(f"{sku} — {(records[0].get('produto') or {}).get('nome') or EMPTY}"
                         for sku,records in grouped.items())
    total_boxes=inspection.get("caixas_recebidas")
    if total_boxes is None or multi_sku:
        total_boxes=sku_values("caixas_recebidas")
    else:
        total_boxes=whole_number(total_boxes)
    invoice=group.get("nota_fiscal")
    if not str(group.get("subprocesso_codigo") or "").strip() and not invoice:
        invoice=process.get("nota_fiscal")
    identification={
        "produto / descrição": sku_descriptions(),
        # In SGQ the customer's product code is the registered SKU.
        "código do cliente": "\n".join(all_skus),
        "cliente": process.get("cliente") or "",
        "processo fst": subprocess_fst_code(process,group),
        "nota fiscal": invoice,
        "lote": sku_text("lote"),
        "material": sku_text("material"),
        "capacidade": sku_text("capacidade"),
        "origem": group.get("origem") or "",
        "transporte": group.get("transporte") or "",
        "quantidade recebida": sku_values("quantidade"),
        "quantidade por caixa": sku_values("quantidade_por_caixa","distinct"),
        "nº de caixas recebidas": total_boxes,
        "n° de caixas recebidas": total_boxes,
        "caixas recebidas": total_boxes,
        "nº caixas recebidas": total_boxes,
        "total de caixas recebidas": total_boxes,
        "chegada no cd": fmt_date(group.get("chegada_cd")),
        "data da inspeção": fmt_date(inspection.get("data_inspecao")),
    }

    for table in doc.tables:
        # Never replace the first range ('1') in the preprinted boxes matrix.
        horizontal_boxes=(len(table.rows)==2 and len(table.columns)>2 and
            "caixas recebidas" in _norm(table.cell(0,0).text) and
            "caixas a avaliar" in _norm(table.cell(1,0).text))
        for row in table.rows:
            cells=row.cells
            if len(cells)>=2 and not horizontal_boxes:
                for idx in range(0,len(cells)-1):
                    label=_norm(cells[idx].text).rstrip(" :")
                    if label in identification:
                        inspection_cell(cells[idx+1],identification[label],8)
            joined=" ".join(c.text for c in cells)
            if "Nível de inspeção" in joined or "Nível I" in joined:
                level=str(inspection.get("nivel_inspecao") or "")
                for cell in cells:
                    if "Nível" in cell.text or "Especial" in cell.text:
                        choice_cell(cell,{"I":"Nível I","II":"Nível II","III":"Nível III","S1":"Especial S1","S2":"Especial S2","S3":"Especial S3","S4":"Especial S4"}.get(level,level),8)
            if len(cells)>=2 and _norm(cells[0].text) in ("quantidade amostrada","quantidade avaliada","qtd avaliada","qnt avaliada","quantidade inspecionada"):
                sampled=inspection.get("total_inspecionado")
                if sampled is None:
                    sampled=inspection.get("tamanho_amostra")
                inspection_cell(cells[1],sampled,8,center=True,whole=True)
            for idx,cell in enumerate(cells[:-1]):
                if _norm(cell.text).rstrip(" :") in (
                    "caixas avaliadas","caixas a avaliar","caixas para avaliar",
                    "caixas a inspecionar","nº caixas avaliadas"):
                    # Do not overwrite a reference table's adjacent header cell.
                    if _norm(cells[idx+1].text) in ("","-","–"):
                        inspection_cell(cells[idx+1],inspection.get("caixas_avaliar"),8,center=True,whole=True)

    by_check={str(x.get("checklist_id")):x for x in check_results}
    by_order={str(x.get("ordem")):x for x in checks}
    for table in doc.tables:
        if not table.rows: continue
        headers=[_norm(c.text) for c in table.rows[0].cells]
        if "análise" in headers and "c" in headers and "nc" in headers and "na" in headers:
            for row in table.rows[1:]:
                order=row.cells[0].text.strip().rstrip(".")
                check=by_order.get(order)
                if not check: continue
                result=by_check.get(str(check.get("id")),{}).get("resultado")
                if len(row.cells)>=6:
                    for column,selected in ((3,"conforme"),(4,"nao_conforme"),(5,"nao_aplicavel")):
                        if result==selected: inspection_cell(row.cells[column],"X",9,center=True)
                        else: set_cell(row.cells[column],"",9,center=True)

    render_dimension_tables_by_sku(doc,items,dim_params,dim_configs,dim_results)

    final_result=str(inspection.get("resultado") or "").lower()
    final_choice="APROVADO" if final_result=="aprovado" else "REPROVADO" if final_result=="reprovado" else ""
    for table in doc.tables:
        for row in table.rows:
            if not row.cells: continue
            label=_norm(row.cells[0].text)
            if label=="resultado final":
                for cell in row.cells[1:]:
                    choice_cell(cell,final_choice,8)
            elif label=="inspecionado por" and len(row.cells)>=2:
                inspection_cell(row.cells[1],inspector,8)
                if len(row.cells)>=4: inspection_cell(row.cells[3],fmt_date(inspection.get("data_inspecao")),8)
            elif label.startswith("responsável técnico") and len(row.cells)>=2:
                set_cell(row.cells[1],"Vanessa T. Casarin – Responsável Técnica – CRF 22864",8)
            elif label.startswith("observação / conclusão") and len(row.cells)>=2:
                inspection_cell(row.cells[1],inspection.get("observacoes"),8)

    emphasize_sampling_tables(doc,inspection)

    photo_table=None
    photo_title=None
    tables=list(doc.tables)
    for index,table in enumerate(tables):
        if any("FOTOS" in (cell.text or "").upper()
               for row in table.rows for cell in row.cells):
            photo_title=table
            if len(table.columns)>=2:
                photo_table=table
            else:
                # Modelo oficial: cabeçalho 1x1 seguido da grade de fotos 3 colunas.
                photo_table=next((candidate for candidate in tables[index+1:]
                    if len(candidate.columns)==3 and any(
                        re.match(r"^Foto\s*\d+",(cell.text or "").strip(),re.I)
                        for row in candidate.rows for cell in row.cells)),None)
            break
    if photos:
        _photo_heading_and_breaks(doc,photo_title or photo_table)
    if not photos:
        removed=set()
        for table in (photo_table,photo_title):
            if table is None or id(table._tbl) in removed:continue
            removed.add(id(table._tbl))
            node=table._tbl
            previous=node.getprevious()
            node.getparent().remove(node)
            if (previous is not None and previous.tag==qn("w:p")
                and not "".join(t.text or "" for t in previous.iter(qn("w:t"))).strip()
                and any(el.get(qn("w:type"))=="page" for el in previous.iter(qn("w:br")))):
                previous.getparent().remove(previous)
    if photos:
        if photo_table is None:
            doc.add_paragraph("FOTOS DA INSPEÇÃO")
            photo_table=doc.add_table(rows=0,cols=3)
            first_photo_row=0
        elif len(photo_table.columns)!=3:
            # A tabela original de duas colunas não pode manter espaços vazios adicionais.
            original=photo_table._tbl
            three=doc.add_table(rows=0,cols=3)
            original.addnext(three._tbl)
            original.getparent().remove(original)
            photo_table=three
            first_photo_row=0
        else:
            header=" ".join(c.text for c in photo_table.rows[0].cells).upper()
            first_photo_row=1 if "FOTOS" in header else 0
        needed=first_photo_row+(len(photos)+2)//3
        while len(photo_table.rows)<needed:photo_table.add_row()
        _configure_photo_grid(photo_table)
        # Remover as linhas de fotografias do formulário que não foram utilizadas.
        while len(photo_table.rows)>needed:
            extra=photo_table.rows[-1]._tr
            extra.getparent().remove(extra)
        for idx,item in enumerate(photos):
            data=photo_bytes(item.get("bytes"))
            if not data:raise ValueError(f"Foto {idx+1} não disponível para compor o laudo.")
            cell=photo_table.cell(first_photo_row+idx//3,idx%3)
            add_photo(cell,data,item.get("caption") or f"Foto {idx+1}",
                      width=2.17,fixed_frame=True)
        for idx in range(len(photos),(needed-first_photo_row)*3):
            set_cell(photo_table.cell(first_photo_row+idx//3,idx%3),"")
        _configure_photo_grid(photo_table)

    out=BytesIO(); doc.save(out); return out.getvalue()

def update_consolidated_page_totals(doc)->None:
    """Calibra texto e resultados PAGE/NUMPAGES em Calibri 8pt, inclusive após atualizar."""
    def field(label):
        field_xml=OxmlElement("w:fldSimple")
        field_xml.set(qn("w:instr"),label+" \\* MERGEFORMAT")
        result_run=OxmlElement("w:r")
        run_pr=OxmlElement("w:rPr")
        fonts=OxmlElement("w:rFonts")
        for attr in ("ascii","hAnsi","eastAsia","cs"):
            fonts.set(qn("w:"+attr),"Calibri")
        run_pr.append(fonts)
        font_size=OxmlElement("w:sz")
        font_size.set(qn("w:val"),"16")
        run_pr.append(font_size)
        font_size_cs=OxmlElement("w:szCs")
        font_size_cs.set(qn("w:val"),"16")
        run_pr.append(font_size_cs)
        result_run.append(run_pr)
        cached=OxmlElement("w:t")
        cached.text="1"
        result_run.append(cached)
        field_xml.append(result_run)
        return field_xml

    for section in doc.sections:
        footer=section.footer
        handled=set()
        for table in footer.tables:
            for row in table.rows:
                for cell in row.cells:
                    identifier=id(cell._tc)
                    if identifier in handled:continue
                    handled.add(identifier)
                    original=str(cell.text or "")
                    if not re.search(r"página",original,re.I) or not re.search(r"de\s+\d+\b",original,re.I):
                        continue
                    p=cell.paragraphs[0]
                    clear_paragraph(p)
                    set_font(p.add_run("Página "),8,bold=True)
                    p._p.append(field("PAGE"))
                    set_font(p.add_run(" de "),8,bold=True)
                    p._p.append(field("NUMPAGES"))
                    for extra in list(cell.paragraphs[1:]):
                        extra._element.getparent().remove(extra._element)
    settings=doc.settings._element
    if settings.find(qn("w:updateFields")) is None:
        update=OxmlElement("w:updateFields")
        update.set(qn("w:val"),"true")
        settings.append(update)


def append_filled_inspection_form(doc,filled_docx:bytes)->None:
    """Adiciona o registro oficial preenchido (sem repetir as páginas da instrução).
    Preserva tabelas, conteúdo e imagens do próprio subprocesso.
    """
    child=Document(BytesIO(filled_docx))
    elements=list(child._element.body)
    start=None
    for index,element in enumerate(elements):
        if element.tag!=qn("w:p"):continue
        line=" ".join((t.text or "") for t in element.iter(qn("w:t"))).strip().upper()
        if line=="REGISTRO DE INSPEÇÃO" or line.startswith("REGISTRO DE INSPEÇÃO "):
            start=index
            break
    if start is None:
        raise ValueError("O modelo da IT não contém o marco REGISTRO DE INSPEÇÃO; "
                         "não é seguro substituí-lo por tabelas genéricas.")
    # Evita páginas vazias criadas por parágrafos ou quebras pendentes antes da nova ficha.
    body=doc._element.body
    while len(body)>1:
        node=body[-2]  # sectPr é o último elemento.
        if node.tag!=qn("w:p"):break
        if any((t.text or "").strip() for t in node.iter(qn("w:t"))):break
        if any(True for _ in node.iter(qn("w:drawing"))):break
        body.remove(node)
    # A própria primeira linha da ficha B inicia a página. Uma segunda quebra
    # explícita aqui criava páginas vazias quando a ficha A terminava em foto.
    image_id=max((int(x.get("id") or 0) for x in body.iter(qn("wp:docPr"))),default=0)
    for index,original in enumerate(elements[start:]):
        if original.tag==qn("w:sectPr"):continue
        cloned=deepcopy(original)
        if index==0 and cloned.tag==qn("w:p"):
            pPr=cloned.find(qn("w:pPr"))
            if pPr is None:
                pPr=OxmlElement("w:pPr")
                cloned.insert(0,pPr)
            page_break=pPr.find(qn("w:pageBreakBefore"))
            if page_break is None:
                page_break=OxmlElement("w:pageBreakBefore")
                pPr.append(page_break)
            page_break.set(qn("w:val"),"true")
            for br in list(cloned.iter(qn("w:br"))):
                if br.get(qn("w:type"))=="page":
                    br.getparent().remove(br)
        # Ids de imagens precisam ser exclusivos em todo o documento consolidado.
        for property_node in cloned.iter(qn("wp:docPr")):
            image_id+=1
            property_node.set("id",str(image_id))
        for blip in cloned.iter(qn("a:blip")):
            image_rel=blip.get(qn("r:embed"))
            if not image_rel:continue
            image_part=child.part.related_parts.get(image_rel)
            if image_part is None:raise ValueError("Imagem sem vínculo no formulário preenchido.")
            new_rel,_=doc.part.get_or_add_image(BytesIO(image_part.blob))
            blip.set(qn("r:embed"),new_rel)
        body.insert(len(body)-1,cloned)


def append_subprocess_appendix(doc, payload:dict) -> None:
    """Anexo individual; não replica o modelo da IT do FST principal."""
    inspection=payload.get("inspection") or {}
    group=payload.get("group") or {}
    items=payload.get("items") or []
    checks=payload.get("checklist") or []
    check_results=payload.get("check_results") or []
    dimensionals=payload.get("dim_results") or []
    params=payload.get("dim_params") or []
    configs=payload.get("dim_configs") or []
    tests=payload.get("tests") or []
    test_results=payload.get("test_results") or []
    photos=payload.get("photos") or []
    code=group.get("subprocesso_codigo") or group.get("codigo") or "SEM-CODIGO"
    doc.add_page_break()
    title=doc.add_paragraph()
    title.add_run(f"ANEXO DE INSPEÇÃO — SUBPROCESSO {code}").bold=True
    doc.add_paragraph(f"Nota fiscal: {group.get('nota_fiscal') or 'Não informada'}")
    doc.add_paragraph(f"Chegada no CD: {fmt_date(group.get('chegada_cd'))}")
    doc.add_paragraph(f"Origem: {group.get('origem') or 'Não informada'} · Transporte: {group.get('transporte') or 'Não informado'}")
    doc.add_paragraph(f"Inspeção: {inspection.get('numero') or ''} · Data: {fmt_date(inspection.get('data_inspecao'))} · Resultado: {str(inspection.get('resultado') or 'pendente').upper()}")
    doc.add_paragraph(f"Amostragem: lote {whole_number(inspection.get('tamanho_lote'))}; amostra {whole_number(inspection.get('tamanho_amostra'))}; nível {inspection.get('nivel_inspecao') or '—'}")
    item_table=doc.add_table(rows=1,cols=7)
    for cell,value in zip(item_table.rows[0].cells,["SKU","Produto","Lote","Qtd. recebida","Caixas recebidas","Caixas inspecionadas","Qtd. por caixa"]):
        set_cell(cell,value,7,bold=True)
    for item in items:
        product=item.get("produto") or {}
        add_row(item_table,[
            product.get("sku") or item.get("codigo_cliente") or "—",
            product.get("nome") or "—",
            item.get("lote") or "—",
            whole_number(item.get("quantidade")),
            whole_number(item.get("caixas_recebidas")),
            whole_number(item.get("caixas_inspecionadas")),
            whole_number(item.get("quantidade_por_caixa")),
        ],7)
    if checks:
        doc.add_paragraph("Verificações")
        by_id={str(r.get("checklist_id")):r for r in check_results}
        table=doc.add_table(rows=1,cols=3)
        for cell,val in zip(table.rows[0].cells,["Verificação","Resultado","Observação"]):set_cell(cell,val,7,bold=True)
        for check in checks:
            value=by_id.get(str(check.get("id")),{})
            add_row(table,[check.get("descricao") or check.get("nome") or check.get("titulo") or f"Item {check.get('ordem') or ''}",
                value.get("resultado") or "pendente",value.get("observacao") or ""],7)
    if dimensionals:
        doc.add_paragraph("Verificações dimensionais")
        names={str(r.get("id")):r.get("nome") for r in params}
        table=doc.add_table(rows=1,cols=5)
        for cell,val in zip(table.rows[0].cells,["Parâmetro","Produto","Amostra","Valor","Conformidade"]):set_cell(cell,val,7,bold=True)
        item_names={str(i.get("id")):str((i.get("produto") or {}).get("sku") or "") for i in items}
        for row in dimensionals:
            add_row(table,[names.get(str(row.get("parametro_id"))) or "Parâmetro",
                item_names.get(str(row.get("processo_item_id"))) or "",
                row.get("sequencia_amostra") or "",row.get("valor") or "",
                "C" if row.get("conforme") is True else "NC" if row.get("conforme") is False else "—"],7)
    if tests:
        doc.add_paragraph("Testes especiais")
        by_id={str(r.get("teste_id")):r for r in test_results}
        table=doc.add_table(rows=1,cols=3)
        for cell,val in zip(table.rows[0].cells,["Teste","Resultado","Observação"]):set_cell(cell,val,7,bold=True)
        for test in tests:
            value=by_id.get(str(test.get("id")),{})
            add_row(table,[test.get("nome") or test.get("descricao") or "Teste",
                value.get("resultado") or "pendente",value.get("observacao") or ""],7)
    if photos:
        doc.add_paragraph("Registro fotográfico")
        table=doc.add_table(rows=0,cols=3)
        for index,photo in enumerate(photos):
            if index%3==0:table.add_row()
            data=photo_bytes(photo.get("bytes"))
            if not data:raise ValueError(f"Foto {index+1} indisponível para o subprocesso {code}.")
            add_photo(table.cell(index//3,index%3),data,
                      photo.get("caption") or f"Foto {index+1}",width=2.17,max_height=2.5)

def inspection_file_name(process_code:str|None,sku:str|None,product_name:str|None=None,collection_name:str|None=None)->str:
    process=fst_code(process_code) if process_code else "FST-SEM-NUMERO"
    sku=str(sku or "SEM-SKU").strip()
    product=str(product_name or "PRODUTO").strip()
    # The visible Word filename is separate from the safe storage object key.
    raw=f"{process} . Conjunto {collection_name.strip()}" if collection_name and collection_name.strip() else f"{process} . {sku} {product}"
    clean=re.sub(r'[\\/:*?"<>|]+'," ",raw)
    clean=re.sub(r"\s+"," ",clean).strip(" .")
    return f"{clean[:170].rstrip(' .')}.docx"
