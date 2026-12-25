using System;
using System.Collections.Generic;
using System.Linq;

namespace NzbDrone.Core.SceneFilters
{
    // Curated seed taxonomy for the scene-type picker dropdown. The dropdown's
    // original behavior — listing only genres already present in the library —
    // is useless for *configuring* a filter before any content is imported.
    // This list pre-populates the picker with the most common genres so there
    // are plenty of choices up front; library genres are merged on top of it.
    //
    // Sourcing: grounded in Pornhub's 2024 Year in Review category data (the
    // recurring worldwide top categories — Anal, Lesbian, MILF, Threesome — plus
    // Hentai, Brazilian, Transgender, Amateur, Mature, and 2024's gainers like
    // Bukkake, Fingering, Public, Cosplay, Behind The Scenes) combined with the
    // standard industry genre set.
    //
    // Curation note: gay male categories are intentionally excluded from the
    // seed list; lesbian categories are kept. This is a preference for the
    // seed list only — the filter engine itself matches whatever
    // genres a scene actually carries, and free-text entries are always accepted.
    public static class SceneFilterSeedGenres
    {
        public static readonly IReadOnlyList<string> Genres = new[]
        {
            "Anal",
            "Amateur",
            "Anime",
            "Asian",
            "BBW",
            "Behind The Scenes",
            "Big Ass",
            "Big Tits",
            "Blonde",
            "Bondage",
            "Brazilian",
            "Bukkake",
            "Blowjob",
            "Cosplay",
            "Creampie",
            "Cuckold",
            "Double Penetration",
            "Ebony",
            "Fingering",
            "Foursome",
            "French",
            "Gangbang",
            "German",
            "Gonzo",
            "Hardcore",
            "Hentai",
            "Interracial",
            "Japanese",
            "Latina",
            "Lesbian",
            "Massage",
            "Masturbation",
            "Mature",
            "MILF",
            "Oral",
            "Orgy",
            "POV",
            "Public",
            "Rough",
            "Softcore",
            "Solo",
            "Step",
            "StrapOn",
            "Tattoo",
            "Threesome",
            "Transgender",
            "Uniform",
            "Vintage",
            "Voyeur",
            "Wet And Messy",
        }.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
