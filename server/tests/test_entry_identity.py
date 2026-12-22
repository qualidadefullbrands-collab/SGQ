import io
import unittest
from docx import Document
from server.docx_generator import generate_inspection


class EntryIdentityTests(unittest.TestCase):
    def test_invoice_is_scoped_to_entry_and_attributes_follow_each_sku(self):
        template = Document()
        labels = ["Processo FST", "Nota fiscal", "Lote", "Material", "Capacidade"]
        table = template.add_table(rows=len(labels), cols=2)
        for row, label in zip(table.rows, labels):
            row.cells[0].text = label
        stream = io.BytesIO()
        template.save(stream)
        payload = {
            "process": {"codigo": "99991", "nota_fiscal": "999"},
            "items": [
                {"produto": {"sku": "QA1"}, "lote": "001", "material": "PET", "capacidade": "50 ml"},
                {"produto": {"sku": "QA2"}, "lote": "002", "material": "PP", "capacidade": "20 ml"},
            ],
        }
        for suffix, nf, expected in [("A", "111", "111"), ("B", None, "–"),
                                     ("B", "  ", "–"), ("B", "222", "222"), ("", None, "999")]:
            with self.subTest(suffix=suffix, invoice=nf):
                payload["group"] = {"subprocesso_codigo": suffix, "nota_fiscal": nf}
                data = generate_inspection(stream.getvalue(), payload)
                doc = Document(io.BytesIO(data))
                values = [row.cells[1].text for row in doc.tables[0].rows]
                self.assertEqual(values, [
                    "FST99991" + ("-" + suffix if suffix else ""), expected,
                    "QA1 — 001\nQA2 — 002", "QA1 — PET\nQA2 — PP", "QA1 — 50 ml\nQA2 — 20 ml",
                ])
