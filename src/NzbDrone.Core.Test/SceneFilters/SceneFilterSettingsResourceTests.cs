using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;

namespace NzbDrone.Core.SceneFilters.Tests
{
    // F6 build gate (packet §E): "Block default PurgeOverride=false honored."
    //
    // The F6 performer-discovery panel's Block action adds a performer to the
    // kill list as DENY-ONLY — it must never carry the purge flag by default.
    // At the resource boundary that contract means:
    //   - an entry arriving via the legacy deny-only path (DeniedPerformers
    //     with empty OverridePerformers) is encoded unflagged,
    //   - an unflagged KillList entry stays unflagged through normalization,
    //   - ToResource round-trips a deny-only entry without inventing a flag,
    //   - and only an explicit \u0000PURGE flag turns a block into a purge.
    // A regression that default-scoped blocks to purge (or dropped the flag)
    // must flip these tests red.
    [TestFixture]
    public class SceneFilterSettingsResourceTests
    {
        [Test]
        public void ToModel_legacy_deny_only_block_stays_deny_only()
        {
            // F6 Block action shape: deny-only entry, no purge flag.
            var resource = new SceneFilterSettingsResource
            {
                DeniedPerformers = new List<string> { "Some Performer" },
                OverridePerformers = new List<string>(),
                KillList = new List<string>()
            };

            var model = resource.ToModel();

            // Canonical kill list holds the normalized name with NO purge flag.
            model.KillList.Should().Equal("someperformer");

            // It lands in the deny projection but NOT the purge projection.
            model.DeniedPerformers.Should().Equal("someperformer");
            model.OverridePerformers.Should().BeEmpty();
        }

        [Test]
        public void ToModel_unflagged_kill_list_entry_stays_deny_only()
        {
            // The canonical wire field with an unflagged entry (the F6 Block
            // action's direct shape) must survive normalization unflagged.
            var resource = new SceneFilterSettingsResource
            {
                KillList = new List<string> { "Some Performer" }
            };

            var model = resource.ToModel();

            model.KillList.Should().Equal("someperformer");
            model.DeniedPerformers.Should().Equal("someperformer");
            model.OverridePerformers.Should().BeEmpty();
        }

        [Test]
        public void ToModel_explicit_purge_flag_is_preserved()
        {
            // Contrast: the SAME name WITH the flag is a purge block. This pins
            // that the flag — not normalization — is what distinguishes the two.
            var resource = new SceneFilterSettingsResource
            {
                KillList = new List<string> { "Some Performer\u0000PURGE" }
            };

            var model = resource.ToModel();

            model.KillList.Should().Equal("someperformer\u0000PURGE");
            model.DeniedPerformers.Should().Equal("someperformer");
            model.OverridePerformers.Should().Equal("someperformer");
        }

        [Test]
        public void ToResource_deny_only_entry_round_trips_without_flag()
        {
            // GET side: a deny-only entity entry must be emitted unflagged;
            // the derived legacy fields agree (deny yes, purge no).
            var entity = new SceneFilterSettings
            {
                KillList = new List<string> { "someperformer" }
            };

            var resource = SceneFilterSettingsResource.ToResource(entity);

            resource.KillList.Should().Equal("someperformer");
            resource.DeniedPerformers.Should().Equal("someperformer");
            resource.OverridePerformers.Should().BeEmpty();
        }

        [Test]
        public void ToResource_purge_flagged_entry_round_trips_flagged()
        {
            // Adversarial C1: the GET side must preserve the purge flag, not just
            // the deny-only case. A purge-flagged entity entry round-trips with the
            // flag intact and lands in BOTH projections.
            var entity = new SceneFilterSettings
            {
                KillList = new List<string> { "someperformer\u0000PURGE" }
            };

            var resource = SceneFilterSettingsResource.ToResource(entity);

            resource.KillList.Should().Equal("someperformer\u0000PURGE");
            resource.DeniedPerformers.Should().Equal("someperformer");
            resource.OverridePerformers.Should().Equal("someperformer");
        }

        [Test]
        public void ToModel_kill_list_takes_precedence_over_contradictory_legacy()
        {
            // Adversarial C2: when KillList is non-empty it is canonical; the
            // contradictory legacy denied/override fields must be IGNORED (not
            // merged). A fallback-order regression (legacy winning) flips this red.
            var resource = new SceneFilterSettingsResource
            {
                KillList = new List<string> { "alice" },
                DeniedPerformers = new List<string> { "bob" },
                OverridePerformers = new List<string> { "carol" }
            };

            var model = resource.ToModel();

            model.KillList.Should().Equal("alice");
            model.DeniedPerformers.Should().Equal("alice");
            model.OverridePerformers.Should().BeEmpty();
        }

        [Test]
        public void ToModel_uuid_entry_is_normalized_verbatim_lowercase()
        {
            // Adversarial C3: UUID-shaped entries are identity-grade — they pass
            // through lowercased with hyphens intact (never CleanMovieTitle'd), so
            // a foreign id never collapses into a display-name form.
            var resource = new SceneFilterSettingsResource
            {
                KillList = new List<string> { "3C0CD77E-1A34-4CA1-AF02-65775CE9EA7B" }
            };

            var model = resource.ToModel();

            model.KillList.Should().Equal("3c0cd77e-1a34-4ca1-af02-65775ce9ea7b");
        }

        [Test]
        public void ToModel_empty_kill_list_falls_back_to_override_only_legacy()
        {
            // Adversarial C3: empty KillList + override-only legacy must encode
            // through EncodeKillList (override-wins) — every override entry is
            // purge-flagged. Pins the legacy fallback path end to end.
            var resource = new SceneFilterSettingsResource
            {
                KillList = new List<string>(),
                DeniedPerformers = new List<string>(),
                OverridePerformers = new List<string> { "alice" }
            };

            var model = resource.ToModel();

            model.KillList.Should().Equal("alice\u0000PURGE");
            model.DeniedPerformers.Should().Equal("alice");
            model.OverridePerformers.Should().Equal("alice");
        }

        [Test]
        public void NormalizeKillList_purge_duplicate_upgrades_deny_only_entry()
        {
            // Adversarial BLOCKER regression: conflicting duplicates of the same
            // normalized name ("Some Performer" deny-only + "someperformer" purge)
            // must NOT silently drop the purge flag. Override-wins: the purge flag
            // survives and the result collapses to one flagged entry.
            var entries = new List<string>
            {
                "Some Performer",
                "someperformer\u0000PURGE"
            };

            SceneFilterSettingsResource.NormalizeKillList(entries)
                .Should().Equal("someperformer\u0000PURGE");
        }
    }
}
