import unittest

from etch_for_altium.footprint_validation import classify_package, validate_footprint


class FootprintValidationTests(unittest.TestCase):
    def passive(self):
        return {"name": "C-0402-H", "pads": [
            {"name": "1", "x_coord": -500000, "y_coord": 0, "x_size_coord": 300000,
             "y_size_coord": 400000, "shape": "rectangular", "hole_coord": 0},
            {"name": "2", "x_coord": 500000, "y_coord": 0, "x_size_coord": 300000,
             "y_size_coord": 400000, "shape": "rectangular", "hole_coord": 0}],
            "tracks": [], "bodies": [{"kind": "step"}],
            "completeness": {"tracks": True, "bodies": True}}

    def test_passive_is_classified_and_symmetric(self):
        footprint = self.passive()
        self.assertEqual(classify_package(footprint), "chip-passive")
        result = validate_footprint(footprint, {"grid_coord": 10000})
        self.assertTrue(result["passed"])

    def test_incomplete_native_families_fail_closed(self):
        footprint = self.passive(); footprint["completeness"] = {"tracks": False, "bodies": False}
        result = validate_footprint(footprint)
        self.assertFalse(result["passed"])
        self.assertEqual(result["counts"]["unsupported"], 2)

    def test_silkscreen_over_pad_is_detected(self):
        footprint = self.passive()
        footprint["tracks"] = [{"x1_coord": -600000, "y1_coord": 0,
                                "x2_coord": -400000, "y2_coord": 0,
                                "width_coord": 100000, "layer": "Top Overlay"}]
        result = validate_footprint(footprint)
        self.assertIn("silkscreen-over-pad", {item["code"] for item in result["findings"]})


if __name__ == "__main__": unittest.main()


def test_ipc_density_default_is_nominal():
    """Owner decision 2026-12-06: Altium's IPC generator gets Nominal (N, IPC Level B) unless an agent asks for L or M."""
    from pathlib import Path
    source = (Path(__file__).parents[1] / "native/managed-plugin/src/Etch.Plugin/IpcFootprintActions.cs").read_text()
    assert 'density_level_default = "N",' in source and "Nominal / IPC Level B" in source
    assert 'density_level_default = "L"' not in source
    assert "use N (Nominal, etch's default) unless the design needs L or M" in source
