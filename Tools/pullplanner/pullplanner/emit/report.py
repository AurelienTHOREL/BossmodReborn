"""Plain damage/timeline report: what hits when, how hard, who died where."""

from __future__ import annotations

from statistics import median


def damage_report(pulls: list[dict]) -> str:
    if not pulls:
        return "# Damage report\n\nno pulls.\n"

    module = pulls[0]["meta"].get("moduleType") or "<unknown module>"
    lines = [
        "# Damage report",
        "",
        f"**Module:** {module}  ",
        f"**Pulls:** {len(pulls)} pulls "
        f"({sum(1 for p in pulls if p['meta']['outcome'] == 'kill')} kills, "
        f"{sum(1 for p in pulls if p['meta']['outcome'] == 'wipe')} wipes)",
    ]

    shas = sorted({p["meta"]["extractorSha"] for p in pulls})
    if len(shas) > 1:
        warning = (
            f"> WARNING: pulls span {len(shas)} extractor versions "
            f"({', '.join(shas)}) — timings and state IDs may not be comparable"
        )
        lines += ["", warning]

    lines += [
        "",
        (
            "| state | reached | median enter | damaging aid | hits/pull | "
            "median/target | max/target | deaths |"
        ),
        "|---|---|---|---|---|---|---|---|",
    ]

    reference = max(pulls, key=lambda p: len(p["timeline"]))
    for state in reference["timeline"]:
        sid = state["id"]
        reached = [p for p in pulls if any(s["id"] == sid for s in p["timeline"])]
        enters = [next(s["enter"] for s in p["timeline"] if s["id"] == sid) for p in reached]
        deaths = sum(1 for p in reached for d in p["deaths"] if d["stateId"] == sid)

        by_aid: dict[int, list[int]] = {}
        hits_by_aid: dict[int, int] = {}
        for p in reached:
            for ev in p["damageEvents"]:
                if ev["stateId"] != sid:
                    continue
                hits_by_aid[ev["aid"]] = hits_by_aid.get(ev["aid"], 0) + 1
                for tgt in ev["targets"]:
                    by_aid.setdefault(ev["aid"], []).append(tgt["taken"])

        label = f"`{sid:X}` {state['name'] or state['comment']}"
        prefix = f"| {label} | {len(reached)}/{len(pulls)} | {median(enters):.1f}s |"
        if not by_aid:
            lines.append(f"{prefix} — | — | — | — | deaths: {deaths} |")
        else:
            for aid, takens in sorted(by_aid.items()):
                lines.append(
                    f"{prefix} {aid} | {hits_by_aid[aid] / len(reached):.1f} "
                    f"| {median(takens):,.0f} | {max(takens):,} | deaths: {deaths} |"
                )
                prefix = "| | | |"

    lines.append("")
    return "\n".join(lines)
