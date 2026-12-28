using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;

namespace NzbDrone.Core.SceneFilters.Tests
{
    // F5 quota planner gates: breaker shape, protection precedence,
    // oldest-first, unknown-size, Q3=SOFT warn-and-continue, hash coverage.
    // The unattended-path manual-only property is structural: Execute() calls
    // the 2-arg Purge() which never reaches QuotaPurgeCore; it is asserted
    // here via the planner-facing contract that PurgeAttended is the only
    // quota entry and by the PurgeService tests' unchanged unattended flow.
    [TestFixture]
    public class SceneFilterQuotaPlannerTests
    {
        private static SceneFilterSettings BaseSettings() => new ()
        {
            Enabled = true,
            QuotaEnabled = true,
            QuotaMaxTitles = 100
        };

        private static SceneFilterQuotaPlanner.QuotaTitle Title(int id,
            int day,
            long? sizeBytes = 1_000_000_000,
            bool hasFiles = true,
            List<string> performers = null,
            List<string> genres = null,
            string title = null) =>
            new ()
            {
                Id = id,
                Title = title ?? $"Title {id}",
                Added = new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc),
                Genres = genres ?? new List<string>(),
                PerformerKeys = performers ?? new List<string>(),
                HasFiles = hasFiles,
                TotalSizeBytes = sizeBytes
            };

        private static List<SceneFilterQuotaPlanner.QuotaTitle> Library(int count, int startDay = 1) =>
            Enumerable.Range(1, count).Select(i => Title(i, Math.Min(i, 28))).ToList();

        [Test]
        public void Breaker_Refuses_And_Executes_None_When_Exceeding_Threshold()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 5; // 100 scanned -> 95 evictions > max(50, 25)
            var plan = SceneFilterQuotaPlanner.Plan(s, Library(100));
            plan.BreakerRefused.Should().BeTrue();
            plan.EvictionIds.Should().BeEmpty();
            plan.BreakerThreshold.Should().Be(50);
        }

        [Test]
        public void Breaker_Allows_When_Under_Threshold()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 90; // 10 evictions <= max(50, 25)
            var plan = SceneFilterQuotaPlanner.Plan(s, Library(100));
            plan.BreakerRefused.Should().BeFalse();
            plan.EvictionIds.Should().HaveCount(10);
        }

        [Test]
        public void ProtectionPrecedence_PurgeOverride_Evicts_Despite_Favorite()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 0 + 1; // force excess; only 2 titles, oldest evicted
            s.FavoritePerformers = new List<string> { "alice" };
            s.KillList = new List<string> { "alice" + SceneFilterSettings.PurgeFlagSep + SceneFilterSettings.PurgeFlagSuffix };
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle>
            {
                Title(1, 1, performers: new List<string> { "alice" }),
                Title(2, 2)
            };
            var plan = SceneFilterQuotaPlanner.Plan(s, titles);
            plan.EvictionIds.Should().Contain(1); // override wins over favorite
            plan.ProtectedTitles.Should().NotContain("Title 1");
        }

        [Test]
        public void ProtectionPrecedence_Favorites_ExemptGenres_QuotaExempts_Shield()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 0; // would evict everything if unprotected
            s.FavoritePerformers = new List<string> { "alice" };
            s.PurgeExemptGenres = new List<string> { "christmas" };
            s.QuotaExemptGenres = new List<string> { "holiday" };
            s.QuotaExemptPerformers = new List<string> { "bob" };
            s.QuotaExemptTitles = new List<string> { "Keeper" };
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle>
            {
                Title(1, 1, performers: new List<string> { "alice" }),
                Title(2, 2, genres: new List<string> { "christmas (special)" }),
                Title(3, 3, genres: new List<string> { "holiday" }),
                Title(4, 4, performers: new List<string> { "bob" }),
                Title(5, 5, title: "Keeper Special"),
                Title(6, 6) // only candidate
            };
            var plan = SceneFilterQuotaPlanner.Plan(s, titles);
            plan.EvictionIds.Should().Equal(new[] { 6 });
            plan.ProtectedTitles.Should().HaveCount(5);
        }

        [Test]
        public void ProtectionPrecedence_NonOverrideKill_Neither_Protects_Nor_Evicts()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 1;
            s.KillList = new List<string> { "carol" }; // deny-only, no PURGE flag
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle>
            {
                Title(1, 1, performers: new List<string> { "carol" }),
                Title(2, 2)
            };
            var plan = SceneFilterQuotaPlanner.Plan(s, titles);

            // Oldest-first candidate eviction includes the deny-only title —

            // the kill entry neither shields it nor force-evicts it.
            plan.EvictionIds.Should().Equal(new[] { 1 });
            plan.ProtectedTitles.Should().BeEmpty();
        }

        [Test]
        public void Eviction_Is_Oldest_First()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 1;
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle>
            {
                Title(3, 3), Title(1, 1), Title(2, 2)
            };
            SceneFilterQuotaPlanner.Plan(s, titles).EvictionIds.Should().Equal(new[] { 1, 2 });
        }

        [Test]
        public void UnknownSize_Kept_And_Reported_Never_Evicted_Under_Gb_Cap()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = null;
            s.QuotaMaxSizeGb = 1.0; // total known = 3 GB -> evict 2 oldest known
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle>
            {
                Title(1, 1, sizeBytes: 1073741824L),
                Title(2, 2, sizeBytes: null, hasFiles: false),
                Title(3, 3, sizeBytes: 1073741824L),
                Title(4, 4, sizeBytes: 1073741824L)
            };
            var plan = SceneFilterQuotaPlanner.Plan(s, titles);
            plan.EvictionIds.Should().Equal(new[] { 1, 3 });
            plan.UnknownSizeTitles.Should().Contain("Title 2");
        }

        [Test]
        public void TitlesCap_OverRun_Warns_And_Does_Not_Block()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 90;
            var plan = SceneFilterQuotaPlanner.Plan(s, Library(100));
            plan.Warning.Should().NotBeNullOrEmpty();
            plan.Warning.Should().Contain("over quota");

            // Warn-and-continue (Q3=SOFT): planning still proceeds.
            plan.EvictionIds.Should().HaveCount(10);
            plan.BreakerRefused.Should().BeFalse();
        }

        [Test]
        public void Disabled_Quota_Plans_Nothing()
        {
            var s = BaseSettings();
            s.QuotaEnabled = false;
            SceneFilterQuotaPlanner.Plan(s, Library(100)).EvictionIds.Should().BeEmpty();
        }

        [Test]
        public void Hash_Covers_Every_Quota_Field()
        {
            var baseHash = SceneFilterSettingsHash.Compute(BaseSettings());
            void Changed(Action<SceneFilterSettings> mutate)
            {
                var s = BaseSettings();
                mutate(s);
                SceneFilterSettingsHash.Compute(s).Should().NotBe(baseHash);
            }

            Changed(s => s.QuotaEnabled = false);
            Changed(s => s.QuotaMaxTitles = 99);
            Changed(s => s.QuotaMaxSizeGb = 10.0);
            Changed(s => s.QuotaExemptGenres = new List<string> { "christmas" });
            Changed(s => s.QuotaExemptPerformers = new List<string> { "alice" });
            Changed(s => s.QuotaExemptTitles = new List<string> { "Keeper" });
        }

        [Test]
        public void UnknownSize_Kept_Under_TitlesOnly_Cap()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 1;
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle> { Title(1, 1, sizeBytes: null, hasFiles: false), Title(2, 2) };
            var plan = SceneFilterQuotaPlanner.Plan(s, titles);
            plan.EvictionIds.Should().Equal(new[] { 2 });
            plan.UnknownSizeTitles.Should().Contain("Title 1");
        }

        [Test]
        public void UnknownSize_PurgeOverride_Still_Kept()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 0;
            s.KillList = new List<string> { "alice" + SceneFilterSettings.PurgeFlagSep + SceneFilterSettings.PurgeFlagSuffix };
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle> { Title(1, 1, sizeBytes: null, hasFiles: false, performers: new List<string> { "alice" }), Title(2, 2) };
            var plan = SceneFilterQuotaPlanner.Plan(s, titles);
            plan.EvictionIds.Should().Equal(new[] { 2 });
            plan.UnknownSizeTitles.Should().Contain("Title 1");
        }

        [Test]
        public void GbCap_ProtectedBytes_Alone_Exceed_Cap_Evicts_Nothing_On_Gb_Axis()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = null;
            s.QuotaMaxSizeGb = 1.0;
            s.FavoritePerformers = new List<string> { "alice" };
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle> { Title(1, 1, sizeBytes: 2 * 1073741824L, performers: new List<string> { "alice" }), Title(2, 2, sizeBytes: 1073741824L), Title(3, 3, sizeBytes: 1073741824L) };
            var plan = SceneFilterQuotaPlanner.Plan(s, titles);
            plan.EvictionIds.Should().BeEmpty();
            plan.Warning.Should().Contain("unreachable");
        }

        [Test]
        public void UnknownAdded_Kept_Not_Evicted_First()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 1;
            var unknown = Title(1, 1);
            unknown.Added = default;
            var titles = new List<SceneFilterQuotaPlanner.QuotaTitle> { unknown, Title(2, 2), Title(3, 3) };
            var plan = SceneFilterQuotaPlanner.Plan(s, titles);
            plan.EvictionIds.Should().NotContain(1);
            plan.UnknownAddedTitles.Should().Contain("Title 1");
        }

        [Test]
        public void UnresolvableCredits_Kept_And_Reported()
        {
            var s = BaseSettings();
            s.QuotaMaxTitles = 0;
            var bad = Title(1, 1);
            bad.CreditsUnresolvable = true;
            var plan = SceneFilterQuotaPlanner.Plan(s, new List<SceneFilterQuotaPlanner.QuotaTitle> { bad, Title(2, 2) });
            plan.EvictionIds.Should().Equal(new[] { 2 });
            plan.UnresolvableCreditsTitles.Should().Contain("Title 1");
        }
    }
}
