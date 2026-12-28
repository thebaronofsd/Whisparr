using System.Collections.Generic;
using Newtonsoft.Json;

namespace NzbDrone.Core.Notifications.Plex.Server
{
    // DTOs for GET library/metadata/{ratingKey} — the ONLY source of a file's
    // absolute disk path (Media.Part.location) for the F4 reverse import.
    // PlexSectionItem carries no path, so delete/import paths must come from here.
    public class PlexMetadataPart
    {
        public string File { get; set; }
        public string Location { get; set; }
    }

    public class PlexMetadataMedia
    {
        [JsonProperty("Part")]
        public List<PlexMetadataPart> Parts { get; set; } = new List<PlexMetadataPart>();

        public int Duration { get; set; }
    }

    public class PlexMetadataItem
    {
        [JsonProperty("ratingKey")]
        public string RatingKey { get; set; }

        public string Title { get; set; }
        public int Year { get; set; }
        public int Duration { get; set; }

        [JsonProperty("Media")]
        public List<PlexMetadataMedia> Media { get; set; } = new List<PlexMetadataMedia>();

        [JsonProperty("Genre")]
        public List<PlexNamedTag> Genres { get; set; } = new List<PlexNamedTag>();

        [JsonProperty("Role")]
        public List<PlexNamedTag> Roles { get; set; } = new List<PlexNamedTag>();

        // First resolvable disk path across Media, or null when fileless/unresolvable.
        // Plex emits the absolute path in either Part.location or Part.file depending on
        // version/config. Plex 1.43.x (observed on htpc, server 1.43.3.10896) populates
        // Part.file with the absolute path and omits Part.location entirely, so fall back
        // to File when Location is absent. Location is preferred when present (canonical).
        // The caller (Classify) re-validates the path (FileInfo/containment/parser), so an
        // edge-case bare filename fails closed rather than importing garbage.
        public string FirstLocation()
        {
            foreach (var media in Media ?? new List<PlexMetadataMedia>())
            {
                foreach (var part in media.Parts ?? new List<PlexMetadataPart>())
                {
                    if (!string.IsNullOrWhiteSpace(part.Location))
                    {
                        return part.Location;
                    }

                    if (!string.IsNullOrWhiteSpace(part.File))
                    {
                        return part.File;
                    }
                }
            }

            return null;
        }
    }

    public class PlexNamedTag
    {
        public string Tag { get; set; }
        public string Name { get; set; }
    }

    public class PlexMetadataContainer
    {
        [JsonProperty("Metadata")]
        public List<PlexMetadataItem> Items { get; set; } = new List<PlexMetadataItem>();
    }

    public class PlexMetadataContainerLegacy
    {
        [JsonProperty("_children")]
        public List<PlexMetadataItem> Items { get; set; } = new List<PlexMetadataItem>();
    }
}
