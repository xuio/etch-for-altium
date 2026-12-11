"""Offline schematic compile check (validate-sheet-plan): BENCH1 B3, B5 and B6 replayed on the final Bench1 book."""
from __future__ import annotations

import copy
import json
from pathlib import Path
import unittest

import test_sheet_drawing_plan_v2 as v2

BOOK = Path(__file__).resolve().parents[1] / "fixtures/sheet-book-bench1-final.json"


def book() -> dict:
    return json.loads(BOOK.read_text(encoding="utf-8"))


def sheet(plan: dict, child: str | None = None) -> list[dict]:
    if child is None:
        return plan["objects"]
    return next(c for c in plan["children"] if c["id"] == child)["objects"]


def label(id_: str, net: str, x_mil: int, y_mil: int) -> dict:
    return {"kind": "net_label", "id": id_, "net": net, "at": {"x": x_mil * 10_000, "y": y_mil * 10_000}}


# SHEET-PORT3: the final Bench1 book names USB_D_N/USB_D_P on MCU with a port and, off the port's wire, with
# same-name net labels; Altium keeps those apart (BENCH1R-1H apply5s: ERC DuplicateNets), so they are findings.
BENCH1_SPLIT = [("MCU", "L134"), ("MCU", "L136"), ("MCU", "L210")]


def rest(report: dict) -> list[dict]:
    return [v for v in report["violations"]
            if not (v["code"] == "PORT_LABEL_SAME_NAME" and (v.get("sheet"), v.get("object_id")) in BENCH1_SPLIT)]


def codes(report: dict, code: str) -> list[tuple[str | None, str | None]]:
    return [(v.get("sheet"), v.get("object_id")) for v in report["violations"] if v["code"] == code]


@unittest.skipUnless(v2.CLI.exists(), "ProviderDataCli is not built")
class SheetNetNamingTests(unittest.TestCase):
    def test_final_bench1_book_has_only_the_port_label_splits(self) -> None:
        rc, report = v2.validate(book())
        self.assertEqual((rc, report["status"]), (3, "invalid"))
        self.assertEqual(codes(report, "PORT_LABEL_SAME_NAME"), BENCH1_SPLIT)
        self.assertEqual(rest(report), [])

    def test_b3_harness_file_not_named_after_its_source_sheet(self) -> None:
        plan = book()
        plan["harness_definitions"][0]["file_name"] = "I2C.Harness"
        rc, report = v2.validate(plan)
        self.assertNotEqual(rc, 0)
        self.assertEqual(codes(report, "HARNESS_FILE_NOT_SHEET_NAMED"), [(None, "I2C")])
        self.assertIn("MCU.Harness", report["violations"][0]["message"])

    def test_b5_label_on_harness_member_net_in_child(self) -> None:
        plan = book()
        sheet(plan, "mcu").extend([label("L-B5-SDA", "I2C_SDA", 8300, 3000), label("L-B5-SCL", "I2C_SCL", 8300, 3200)])
        _, report = v2.validate(plan)
        self.assertEqual(codes(report, "NET_MULTIPLE_NAMES"), [("MCU", "L-B5-SDA"), ("MCU", "L-B5-SCL")])
        self.assertIn("I2C.SDA (harness port I2C member SDA)", report["violations"][0]["message"])

    def test_b6_label_on_harness_net_named_by_parent_sheet_entry(self) -> None:
        plan = book()
        sheet(plan).extend([label("L-B6-SDA", "I2C_SDA", 6800, 4900), label("L-B6-SCL", "I2C_SCL", 6900, 4700)])
        _, report = v2.validate(plan)
        self.assertEqual(codes(report, "NET_MULTIPLE_NAMES"), [("TOP", "L-B6-SDA"), ("TOP", "L-B6-SCL")])
        self.assertIn("harness sheet entry MCU.I2C member SDA", report["violations"][0]["message"])

    def test_label_power_port_and_port_names_on_one_net(self) -> None:
        plan = book()
        mcu = sheet(plan, "mcu")
        port = next(o for o in mcu if o["kind"] == "port" and o["name"] == "USB_D_P")
        x, y = port["at"]["x"], port["at"]["y"]
        mcu.append({"kind": "net_label", "id": "L-PORT", "net": "USB_DP", "at": {"x": x, "y": y}})
        _, report = v2.validate(plan)
        self.assertEqual(codes(report, "NET_MULTIPLE_NAMES"), [("MCU", "L-PORT")])
        self.assertIn("port USB_D_P)", report["violations"][0]["message"])

    def test_same_name_label_and_any_source_sheet_harness_file_pass(self) -> None:
        plan = book()
        plan["harness_definitions"][0]["file_name"] = "Top.Harness"
        mcu = sheet(plan, "mcu")
        port = next(o for o in mcu if o["kind"] == "port" and o["name"] == "USB_D_N")
        mcu.append({"kind": "net_label", "id": "L-SAME", "net": "USB_D_N", "at": dict(port["at"])})
        _, report = v2.validate(plan)
        self.assertEqual(rest(report), [])  # a same-name label ON the port's net is joined: no new finding


    def test_sheet_port3_label_named_like_a_port_but_not_wired_to_it_is_refused(self) -> None:
        # SHEET-PORT3 (BENCH1R-1H Flag 3): Altium does not join a port and a same-name net label on one sheet.
        plan = book()
        mcu = sheet(plan, "mcu")
        mcu.extend([{"kind": "wire", "id": "W-SPLIT", "vertices": [{"x": 100 * 10_000, "y": 100 * 10_000},
                                                                   {"x": 400 * 10_000, "y": 100 * 10_000}]},
                    label("L-SPLIT", "USB_D_N", 200, 100)])
        _, report = v2.validate(plan)
        self.assertEqual(codes(report, "PORT_LABEL_SAME_NAME"), BENCH1_SPLIT + [("MCU", "L-SPLIT")])
        message = next(v["message"] for v in report["violations"] if v["code"] == "PORT_LABEL_SAME_NAME")
        self.assertIn("not joined", message)
        self.assertIn("Draw a wire", message)


if __name__ == "__main__":
    unittest.main()
