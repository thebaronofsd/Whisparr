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

        // First Part.location across Media, or null when fileless/unresolvable.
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
