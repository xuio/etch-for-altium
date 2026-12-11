"""Execute the Worker's own Altium-free layer resolver and pixel affine (RenderLayerResolver.cs) through the
RenderLayerTests table (same pattern as test_dialog_structural_identity: dotnet runs the linked source)."""
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]


@pytest.fixture(scope="module")
def resolver_cases():
    if not shutil.which("dotnet"):
        pytest.skip("the shared layer resolver table requires dotnet")
    project = ROOT / "native/managed-plugin/tools/RenderLayerTests/RenderLayerTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=120, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return set(json.loads(result.stdout.strip().splitlines()[-1])["passed"])


@pytest.mark.parametrize("case", [
    # review A: a stack name and the L<n> position pointing at different layers is refused
    "name_vs_position_ambiguous_L3", "name_vs_position_ambiguous_l_3", "name_vs_position_ambiguous_L-3",
    "name_and_position_agree_L2", "position_past_named_range", "unknown_position", "unknown_name",
    # Mid-Layer numbers the stack skips
    "skipped_mid_generic_3", "skipped_mid_generic_2_unknown", "skipped_mid_position_3", "top_is_not_midlayer0",
    "literal_generic_name_conflict", "generic_number_ignores_stack_name",
    # case/separator collisions, DUPLICATE_LAYER
    # Mid-Layer / Internal Plane by stack name vs V6 id vs L<n>: one layer or AMBIGUOUS_LAYER; stub = production table (sessionI3 item 5)
    "mid_name_vs_v6_id_ambiguous", "mid_name_vs_v6_id_ambiguous_spellings", "mid_by_stack_name", "mid_by_v6_id_unshadowed",
    "mid_by_position", "mid_name_vs_position_ambiguous", "mid_v6_id_of_layer_named_L3", "plane_name_vs_v6_id_ambiguous",
    "plane_by_position", "mid_name_and_v6_id_agree", "fixed_name_vs_mid_stack_name_ambiguous", "fixed_stub_is_production_table",
    "separator_case_collision", "slash_is_not_a_separator",
    # writer layer names: one spelling rule for input and readback (Multi Layer == Multi-Layer)
    "writer_layer_multi_layer_spellings", "writer_layer_keep_out_spellings", "writer_layer_different_layers_differ",
    "writer_layer_underscore_significant", "writer_layer_null_never_matches", "writer_layer_fixed_name_uses_same_key",
    # resource/capture file names: -L<n> keeps slug-alike stack layers apart (sessionI3 item 3)
    "file_layer_slug_collision_split", "file_layer_fixed_name_unsuffixed", "duplicate_top_layer_vs_L1", "first_error_wins",
    "fixed_top_agrees_with_stack_L1", "ordered_set", "plane_by_name", "plane_generic", "plane_short_generic",
    # affine: whole-pixel fit, +-1 px, px_to_mm inverts mm_to_px
    "affine_scale_from_whole_pixels", "affine_within_one_px",
    # SchDoc region crop (RenderSchRegionMath.cs): int32 safety, sheet check, crop origin/clamp, mil->mm, position proof
    "sch_arg_tcoord_fits", "sch_arg_overflow_is_null", "sch_fit_span_default", "sch_fit_span_capped_by_int32",
    "sch_fit_span_none_far_out", "sch_region_on_sheet", "sch_region_off_sheet", "sch_crop_subtracts_client_origin",
    "sch_crop_clamped_to_canvas", "sch_png_shift", "sch_mm_affine_equals_mil_affine",
    "sch_pin_line_from_location_length_orientation", "sch_dominant_background", "sch_proof_passes_true_mapping",
    "sch_proof_records_peak_and_second_best", "sch_proof_fails_offset_y", "sch_proof_fails_offset_x",
    "sch_proof_within_tolerance", "sch_proof_needs_both_axes", "sch_proof_skips_offframe", "sch_alias_periodic_pins_refused",
    "sch_alias_periodic_pins_without_anchor_ambiguous",
    # review U6b D1: anchors and column-end pins get reserved proof slots
    "sch_single_column_connector_26_pins_passes", "sch_single_column_connector_pitch_offset_refused",
    "sch_single_column_connector_without_reservation_ambiguous", "sch_proof_selection_reserves_anchors_then_column_ends",
    "sch_alias_repeated_parts_refused", "sch_alias_far_repeated_part_refused", "sch_far_repeated_parts_true_offset_passes", "sch_scan_window_is_crop_extent",
    "sch_repeated_parts_true_offset_passes", "sch_alias_grid_refused", "sch_pitch_too_small_refused",
    "sch_filled_area_is_not_a_line", "sch_fill_background_boundary_is_not_a_line", "sch_pin_text_is_not_a_line",
    "sch_three_of_four_passes", "sch_two_of_three_fails", "sch_clearly_lower", "sch_background_native_sheet_colour",
    "sch_background_crop_mode_not_canvas", "sch_colorref_to_rgb", "sch_dpi_host_system_aware_144_allowed",
    "sch_dpi_unaware_window_on_144_refused", "sch_dpi_system_aware_other_monitor_refused", "sch_dpi_per_monitor_allowed",
    "sch_dpi_unaware_thread_refused", "sch_dpi_crop_off_monitor_refused", "sch_dpi_system_aware_thread_on_other_dpi_monitor_refused", "sch_obscured_names_covering_windows",
    "sch_unobscured_when_clear", "sch_layered_alpha_zero_window_not_covering", "sch_visible_area_is_client_intersection", "sch_docked_side_bar_beside_canvas_passes",
    "sch_side_bar_over_ancestor_only_not_covering", "sch_panel_overlapping_crop_refused", "sch_panel_on_canvas_not_on_crop_passes", "sch_host_canvas_allowed", "sch_host_parent_same_origin_allowed",
    "sch_host_parent_other_origin_refused", "sch_host_foreign_refused", "sch_region_clamped_to_sheet", "sch_snap_to_dxp_unit",
    "sch_wire_segments_axis_aligned",
    "sch_svg_sheet_scale_6_4", "sch_svg_sheet_scale_axis_mismatch_refused", "sch_svg_sheet_scale_degenerate_refused", "sch_svg_point_u500_body_corner",
    "sch_svg_viewbox_u500_body", "sch_svg_crop_root_tag", "sch_svg_group_endpoints", "sch_svg_metafile_bare_uid_nested_groups",
    "sch_svg_metafile_mapping_by_own_group", "sch_sheet_native_extent_wins_over_iso_style", "sch_sheet_style_table_only_when_native_unreadable", "sch_sheet_small_custom_tcoord", "sch_sheet_small_custom_declared_mil_not_dxp", "sch_sheet_declared_dxp_trusted", "sch_pin_drawn_filter",
    "sch_svg_mapping_check_passes", "sch_svg_mapping_check_one_mil_offset_refused", "sch_svg_mapping_check_absent_group_off_line_refused",
    "sch_svg_mapping_check_too_few_points_refused",
    # half-turn text drawn upright as Altium shows it (SchSvgText; native export writes rotate(-180 x y))
    "sch_svg_half_turn_text_upright", "sch_svg_half_turn_positive_180", "sch_svg_half_turn_anchor_flips",
    "sch_svg_half_turn_leaves_others", "sch_svg_half_turn_counts_each",
    # writer stack-layer lookup (RoomActions.StackLayer): user-renamed stacks, V6 names by layer id
    "stack_renamed_top_by_v6_id", "stack_renamed_bottom_by_v6_id", "stack_renamed_own_name_exact", "stack_renamed_own_name_spelling",
    "stack_v6_generic_names", "stack_unknown_is_null", "stack_no_position_rule", "stack_board_name_beats_v6_name",
    "stack_default_names_unchanged", "stack_not_found_lists_copper_names",
    # route write guard (RouteApplyGuard): DRC delta + touched-pour repour
    "guard_drc_unchanged_5_to_5", "guard_drc_unrouted_renamed_same_net_not_new", "guard_drc_new_rows_refuse",
    "guard_drc_declared_rows_allowed", "guard_drc_removed_only_passes", "guard_drc_swap_counts_as_new",
    "guard_drc_key_drops_unrouted_endpoints", "guard_drc_below_limit_is_plain_delta",
    "guard_drc_at_limit_window_churn_excluded", "guard_drc_at_limit_always_refused",
    "guard_drc_at_limit_plan_net_unrouted_kept", "guard_drc_at_limit_no_plan_nets_keeps_all",
    "guard_repour_touched_layer_only", "guard_repour_margin_included",
    "guard_repour_via_all_layers", "guard_repour_nothing_touched_empty",
    "guard_accepted_room_row_by_component", "guard_accepted_unrelated_row_unmatched",
    "guard_accepted_owner_component_and_text", "guard_accepted_object_rule",
])
def test_resolver_table_case_passed(resolver_cases, case):
    assert case in resolver_cases


def test_inverse_checked_on_every_sample(resolver_cases):
    assert sum(name.startswith("px_to_mm_inverts_mm_to_px_") for name in resolver_cases) == 9


def test_every_native_sheet_svg_goes_through_the_half_turn_fix():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/RenderActions.cs").read_text(encoding="utf-8")
    wrapper = source[source.index("private static bool TrySchDocNativeSvg("):]
    wrapper = wrapper[:wrapper.index("\n    }\n")]
    assert "TryExportSvg(schematic, svgPath, stamp)" in wrapper and "SchSvgText.UprightHalfTurnText(" in wrapper
