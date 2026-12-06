"""Managed tracks are undirected: Altium re-orders a track's end points on save (live: 26.12, lower x then lower y
first), so the save/reopen readback and the no-op check must accept either orientation."""

from pathlib import Path

ROOM = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/RoomActions.cs").read_text(encoding="utf-8")


def test_track_geometry_matches_either_orientation():
    assert '"eTrackObject" => TrackMatches((PCB.IPCB_Track)primitive, props),' in ROOM
    body = ROOM[ROOM.index("private static bool TrackMatches("):]
    body = body[:body.index("private static bool ArcMatches(")]
    assert "(Same(start, first) && Same(end, second)) || (Same(start, second) && Same(end, first))" in body
    assert 'Near(RequiredInteger(props, "width_nm")' in body
