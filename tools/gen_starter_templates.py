"""Generate StarterTemplates.cs All[] entries from crop-templates.json."""
from __future__ import annotations

import json
import re
from pathlib import Path

SRC = Path(r"C:\Users\akank\Downloads\MFM-crop-templates\crop-templates\crop-templates.json")
OUT = Path(r"C:\mfm-be-storefront\src\MicroFarmManager.Api\Endpoints\StarterTemplates.Generated.partial.txt")

STAGE_META = {
    "soak": ("Soak", "hours", "#0ea5e9"),
    "germination_blackout": ("Blackout", "days", "#475569"),
    "light_grow": ("Lights", "days", "#65a30d"),
    "inoculation": ("Inoculation", "days", "#0ea5e9"),
    "incubation_colonization": ("Colonization", "days", "#475569"),
    "fruiting_pin_to_harvest": ("Fruiting", "days", "#65a30d"),
    "composting": ("Composting", "days", "#a47148"),
    "spawn_run": ("Spawn run", "days", "#475569"),
    "case_run": ("Case run", "days", "#6366f1"),
    "venting_pinning": ("Pinning", "days", "#0ea5e9"),
    "pin_to_harvest": ("Pin to harvest", "days", "#65a30d"),
    "propagation": ("Propagation", "days", "#0ea5e9"),
    "veg_growth": ("Veg growth", "days", "#65a30d"),
    "sow_to_bloom": ("Sow to bloom", "days", "#f43f5e"),
}
SKIP = {
    "harvest",
    "flush_rest_repeat",
    "cropping_flushes",
    "first_harvest",
    "repeat_harvest",
    "bloom_harvest",
}
VERT_CAT = {
    "microgreens": "microgreens",
    "mushrooms": "mushrooms",
    "herbs": "herbs",
    "edible_flowers": "edible_flowers",
}


def esc(s: str) -> str:
    cleaned = (
        (s or "")
        .replace("\u2014", "-")
        .replace("\u2013", "-")
        .replace("\u2018", "'")
        .replace("\u2019", "'")
        .replace("\u201c", '"')
        .replace("\u201d", '"')
    )
    return cleaned.replace("\\", "\\\\").replace('"', '\\"')


def variety_from(other_names: str, botanical: str) -> str:
    if not other_names:
        return "Standard"
    first = other_names.split(";")[0].strip()
    m = re.match(r"(.+?)\s*\(Hindi\)", first)
    if m:
        return m.group(1).strip()
    if botanical and first == botanical:
        return "Standard"
    if "," in first and len(first) > 40:
        first = first.split(",")[0].strip()
    return first[:60] if first else "Standard"


def pack_weight(vertical: str, seed: float) -> int:
    if vertical == "microgreens":
        return 200 if seed >= 150 else 100
    if vertical == "mushrooms":
        return 250
    if vertical == "herbs":
        return 50
    return 30


def tray_medium(vertical: str) -> tuple[str, str]:
    if vertical == "microgreens":
        return "1020_shallow", "coco_coir"
    if vertical == "mushrooms":
        return "custom", "substrate_block"
    if vertical == "herbs":
        return "custom", "coco_coir"
    return "custom", "soil"


def stages_of(t: dict) -> list[tuple[str, float, str, str]]:
    attrs = t.get("attributes") or {}
    out: list[tuple[str, float, str, str]] = []
    for s in t.get("stages") or []:
        code = s["code"]
        if code in SKIP or s.get("repeats"):
            continue
        dur = s.get("duration")
        if dur is None or dur == 0:
            continue
        meta = STAGE_META.get(code)
        if not meta:
            continue
        name, unit, color = meta
        if code == "soak":
            hours = attrs.get("presoak_h")
            if hours and hours > 0:
                amount = float(hours)
            else:
                amount = round(float(dur) * 24, 1)
            unit = "hours"
        else:
            amount = round(float(dur), 1)
            unit = s.get("duration_unit") or unit
        if amount <= 0:
            continue
        out.append((name, amount, unit, color))
    return out


def legacy(stages: list[tuple[str, float, str, str]]) -> tuple[float, float, float]:
    soak = sum(a for _, a, u, _ in stages if u == "hours")
    days = [a for _, a, u, _ in stages if u == "days"]
    germ = days[0] if days else 0.0
    light = sum(days[1:]) if len(days) > 1 else 0.0
    return soak, germ, light


def mid_range(s: str) -> float | None:
    nums = re.findall(r"\d+(?:\.\d+)?", s or "")
    if not nums:
        return None
    vals = [float(x) for x in nums]
    return round(sum(vals) / len(vals), 1)


def botanical_for(key: str, other: str) -> str:
    """Only return a true Latin binomial (or a known fixed map entry)."""
    fixed = {
        "mg_chia": "Salvia hispanica",
        "mush_oyster": "Pleurotus ostreatus",
        "mush_pink_oyster": "Pleurotus djamor",
        "mush_lions_mane": "Hericium erinaceus",
        "mush_shiitake": "Lentinula edodes",
        "mush_button": "Agaricus bisporus",
        "flower_nasturtium": "Tropaeolum majus",
        "flower_viola": "Viola tricolor",
        "flower_pansy": "Viola × wittrockiana",
        "flower_borage": "Borago officinalis",
        "flower_calendula": "Calendula officinalis",
    }
    if key in fixed:
        return fixed[key]
    for part in (other or "").split(";"):
        part = part.strip()
        # Genus species, optionally with × hybrid mark — not common English names.
        if "×" in part or re.match(r"^[A-Z][a-z]+ [a-z]{3,}(?: [a-z]+)?$", part):
            # Reject multi-word English that happens to look similar (e.g. "Black oil sunflower").
            words = part.replace("×", " ").split()
            if len(words) == 2 and words[1].islower():
                return part
            if "×" in part:
                return part
    return ""


def main() -> None:
    data = json.loads(SRC.read_text(encoding="utf-8"))
    lines: list[str] = []
    for t in data["templates"]:
        key = t["key"]
        tid = "tpl-" + key.replace("_", "-")
        vertical = t["vertical"]
        cat = VERT_CAT[vertical]
        name = t["name"]
        other = t.get("other_names") or ""
        bot = botanical_for(key, other)
        variety = variety_from(other, bot)
        if key == "flower_viola":
            variety = "Johnny-jump-up"
        elif key == "flower_calendula":
            variety = "Pot marigold"
        elif key.startswith("flower_") and variety == bot:
            variety = "Standard"

        d = t.get("defaults") or {}
        a = t.get("attributes") or {}
        seed = d.get("seed_g_per_unit")
        yld = d.get("expected_yield_per_unit")
        seed_missing = seed is None
        yld_missing = yld is None
        if seed_missing:
            seed = 1
        if yld_missing:
            yld = 1

        st = stages_of(t)
        soak, germ, light = legacy(st)
        tray, medium = tray_medium(vertical)
        pack = pack_weight(vertical, 0 if seed_missing else float(seed))
        sku = key.replace("_", "-")
        notes = t.get("notes") or ""
        if seed_missing:
            notes = (notes + " Seed weight was not in the sources, so the recipe uses 1 g as a placeholder.").strip()
        if yld_missing:
            notes = (notes + " Gram yield was not in the sources, so the recipe uses 1 g until you set it.").strip()

        temp, rh = "null", "null"
        if vertical == "mushrooms":
            mt = mid_range(a.get("fruit_temp_c") or "")
            mr = mid_range(a.get("fruit_rh_pct") or "")
            if mt is not None:
                temp = f"{mt}m"
            if mr is not None:
                rh = f"{mr}m"

        crop_name = name
        recipe_name = f"{name} starter"
        product_name = f"{name} ({pack} g)"
        # Keep distinct sellable names when the same plant exists as a microgreen.
        if key == "herb_parsley":
            crop_name = "Parsley plants"
            recipe_name = "Parsley plants starter"
            product_name = f"Parsley plants ({pack} g)"
        elif key == "herb_dill":
            crop_name = "Dill plants"
            recipe_name = "Dill plants starter"
            product_name = f"Dill plants ({pack} g)"
        elif key == "flower_nasturtium":
            crop_name = "Nasturtium blooms"
            recipe_name = "Nasturtium blooms starter"
            product_name = f"Nasturtium blooms ({pack} g)"
        elif key == "flower_borage":
            crop_name = "Borage blooms"
            recipe_name = "Borage blooms starter"
            product_name = f"Borage blooms ({pack} g)"

        if st:
            stages_arg = (
                "["
                + ", ".join(
                    f'new GrowStageDto {{ Name = "{n}", Amount = {amt}m, Unit = "{u}", Color = "{c}" }}'
                    for n, amt, u, c in st
                )
                + "]"
            )
        else:
            stages_arg = "Array.Empty<GrowStageDto>()"

        lines.append(
            "        new("
            f'"{tid}", "{esc(crop_name)}", "{esc(bot)}", "{cat}", "{esc(variety)}", '
            f'"{esc(recipe_name)}", "{tray}", "{medium}", {seed}m, {soak}m, {germ}m, {light}m, '
            f'{yld}m, {temp}, {rh}, "{esc(product_name)}", "{sku}", {pack}m, 0m, '
            f'"{esc(notes)}", {stages_arg}),'
        )

    OUT.write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"wrote {len(lines)} templates to {OUT}")


if __name__ == "__main__":
    main()
