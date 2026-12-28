using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Performers;
using NzbDrone.Core.Movies.Studios;

namespace NzbDrone.Core.SceneFilters.Tests
{
    // F6 discovery service: Block deny-only, Star favorites (+rule allow),
    // confirmed-only purge flagging, disabled gate, local-status mapping.
    [TestFixture]
    public class SceneFilterDiscoverTests
    {
        private sealed class FakeSettingsService : ISceneFilterSettingsService
        {
            public SceneFilterSettings Settings { get; set; } = new SceneFilterSettings();
            public SceneFilterSettings GetSettings() => Settings;
            public void Save(SceneFilterSettings settings) => Settings = settings;
            public List<string> GetAvailableGenres() => new List<string>();
        }

        private sealed class FakeRuleService : ISceneFilterRuleService
        {
            public List<SceneFilterRule> Rules { get; set; } = new List<SceneFilterRule>();
            public List<SceneFilterRule> GetAll() => Rules;
            public SceneFilterRule Get(int id) => Rules.FirstOrDefault(r => r.Id == id);
            public SceneFilterRule Save(SceneFilterRule rule)
            {
                var idx = Rules.FindIndex(r => r.Id == rule.Id);
                if (idx >= 0)
                {
                    Rules[idx] = rule;
                }
                else
                {
                    Rules.Add(rule);
                }

                return rule;
            }

            public void Delete(int id)
            {
                Rules.RemoveAll(r => r.Id == id);
            }

            public List<SceneFilterRule> GetEffective(SceneFilterSettings settings) => GetAll();
        }

        private sealed class FakeSearch : ISearchForNewMovie
        {
            public List<Performer> Results { get; set; } = new List<Performer>();
            public int Calls { get; private set; }
            public List<Movie> SearchForNewMovie(string title) => new List<Movie>();
            public List<Movie> SearchForNewScene(string title) => new List<Movie>();
            public List<Performer> SearchForNewPerformer(string title)
            {
                Calls++;
                return Results;
            }

            public List<object> SearchForNewEntity(string title, ItemType itemType) => new List<object>();
            public MovieMetadata MapMovieToTmdbMovie(MovieMetadata movie) => movie;
            public List<Studio> SearchForNewStudio(string title) => new List<Studio>();
        }

        private FakeSettingsService _settings;
        private FakeRuleService _rules;
        private FakeSearch _search;
        private SceneFilterDiscoverService _subject;

        [SetUp]
        public void SetUp()
        {
            _settings = new FakeSettingsService();
            _rules = new FakeRuleService
            {
                Rules = new List<SceneFilterRule>
                {
                    new SceneFilterRule { Id = 7, Name = "Solo Queens", AllowedPerformers = new List<string>() }
                }
            };
            _search = new FakeSearch();
            _subject = new SceneFilterDiscoverService(_search, _settings, _rules, enabledOverride: true);
        }

        [Test]
        public void Disabled_gate_blocks_all_actions()
        {
            var disabled = new SceneFilterDiscoverService(_search, _settings, _rules, enabledOverride: false);
            disabled.IsEnabled.Should().BeFalse();
            Action search = () => disabled.Search("x");
            search.Should().Throw<DiscoverDisabledException>();
            Action block = () => disabled.Block("x");
            block.Should().Throw<DiscoverDisabledException>();
            Action star = () => disabled.Star("x");
            star.Should().Throw<DiscoverDisabledException>();
        }

        [Test]
        public void Block_adds_deny_only_entry_and_is_idempotent()
        {
            _subject.Block("Some Performer");
            _subject.Block("Some Performer");
            _subject.Block("someperformer");

            _settings.Settings.KillList.Should().Equal("someperformer");
            _settings.Settings.DeniedPerformers.Should().Equal("someperformer");
            _settings.Settings.OverridePerformers.Should().BeEmpty();
        }

        [Test]
        public void Block_never_upgrades_existing_purge_flag_nor_downgrades_it()
        {
            _settings.Settings.KillList = new List<string> { "someperformer" + SceneFilterSettings.PurgeFlagSep + SceneFilterSettings.PurgeFlagSuffix };
            _subject.Block("Some Performer");
            _settings.Settings.OverridePerformers.Should().Equal("someperformer");
            _settings.Settings.KillList.Should().HaveCount(1);
        }

        [Test]
        public void Purge_flag_requires_confirmation()
        {
            _subject.Block("Some Performer");

            Action unconfirmed = () => _subject.SetPurgeFlag("Some Performer", true, confirmed: false);
            unconfirmed.Should().Throw<InvalidOperationException>();
            _settings.Settings.OverridePerformers.Should().BeEmpty();

            _subject.SetPurgeFlag("Some Performer", true, confirmed: true);
            _settings.Settings.OverridePerformers.Should().Equal("someperformer");
        }

        [Test]
        public void Star_adds_favorite_and_optional_rule_allow()
        {
            _subject.Star("Some Performer", ruleId: 7);
            _subject.Star("Some Performer", ruleId: 7);

            _settings.Settings.FavoritePerformers.Should().Equal("someperformer");
            _rules.Get(7).AllowedPerformers.Should().Equal("someperformer");
        }

        [Test]
        public void Star_unknown_rule_throws_without_any_write()
        {
            Action act = () => _subject.Star("Some Performer", ruleId: 999);
            act.Should().Throw<InvalidOperationException>();

            // Atomic: no partial favorite write on validation failure.
            _settings.Settings.FavoritePerformers.Should().BeEmpty();
        }

        [Test]
        public void SetPurgeFlag_on_never_blocked_performer_blocks_first_then_flags()
        {
            _subject.SetPurgeFlag("Some Performer", true, confirmed: true);

            _settings.Settings.KillList.Should().HaveCount(1);
            _settings.Settings.DeniedPerformers.Should().Equal("someperformer");
            _settings.Settings.OverridePerformers.Should().Equal("someperformer");
        }

        [Test]
        public void SetPurgeFlag_confirmed_false_downgrades_purge_to_deny_only()
        {
            _subject.SetPurgeFlag("Some Performer", true, confirmed: true);
            _settings.Settings.OverridePerformers.Should().Equal("someperformer");

            _subject.SetPurgeFlag("Some Performer", false, confirmed: true);

            _settings.Settings.KillList.Should().Equal("someperformer");
            _settings.Settings.OverridePerformers.Should().BeEmpty();
        }

        [Test]
        public void Search_reflects_Block_and_Star_immediately_from_raw_cache()
        {
            var id = Guid.NewGuid().ToString();
            _search.Results = new List<Performer>
            {
                new Performer { Name = "Some Performer", ForeignId = id, TpdbId = id, Gender = Gender.Female }
            };

            var before = _subject.Search("some performer");
            before[0].IsBlocked.Should().BeFalse();
            before[0].IsFavorite.Should().BeFalse();

            _subject.Block(id);
            _subject.Star(id, ruleId: 7);

            // Same term -> served from raw cache, but status is recomputed.
            var after = _subject.Search("some performer");
            _search.Calls.Should().Be(1);
            after[0].IsBlocked.Should().BeTrue();
            after[0].IsFavorite.Should().BeTrue();
            after[0].AllowedInRules.Should().Equal("Solo Queens");
        }

        [Test]
        public void Search_cache_hit_succeeds_while_rate_limited()
        {
            _search.Results = new List<Performer>
            {
                new Performer { Name = "Some Performer", Gender = Gender.Female }
            };

            _subject.Search("cached-term");
            _search.Calls.Should().Be(1);

            for (var i = 0; i < 9; i++)
            {
                _subject.Search("other" + i);
            }

            // Rate budget exhausted for upstream calls; cache hit is free.
            _subject.Search("cached-term").Should().NotBeEmpty();
            Action act = () => _subject.Search("uncached-term");
            act.Should().Throw<DiscoverRateLimitedException>();
        }

        [Test]
        public void Unblock_removes_entry_and_unstar_removes_favorite()
        {
            _subject.Block("Some Performer");
            _subject.Star("Some Performer");
            _subject.Unblock("Some Performer");
            _subject.Unstar("Some Performer");

            _settings.Settings.KillList.Should().BeEmpty();
            _settings.Settings.FavoritePerformers.Should().BeEmpty();
        }

        [Test]
        public void Search_maps_local_status_and_caches_by_term()
        {
            var id = Guid.NewGuid().ToString();
            _search.Results = new List<Performer>
            {
                new Performer
                {
                    Name = "Some Performer",
                    ForeignId = id,
                    TpdbId = id,
                    Gender = Gender.Female,
                    Ethnicity = Ethnicity.Asian,
                    Images = new List<MediaCover.MediaCover>
                    {
                        new MediaCover.MediaCover(MediaCoverTypes.Headshot, "https://img/headshot.jpg")
                    }
                }
            };
            _settings.Settings.KillList = new List<string> { id };
            _settings.Settings.FavoritePerformers = new List<string> { id };
            _rules.Get(7).AllowedPerformers = new List<string> { id };

            var first = _subject.Search("some performer");
            var second = _subject.Search("Some Performer");

            _search.Calls.Should().Be(1); // second hit served from cache
            first.Should().HaveCount(1);
            first[0].Name.Should().Be("Some Performer");
            first[0].ImageUrl.Should().Be("https://img/headshot.jpg");
            first[0].Gender.Should().Be("Female");
            first[0].Ethnicity.Should().Be("Asian");
            first[0].IsBlocked.Should().BeTrue();
            first[0].IsPurgeFlagged.Should().BeFalse();
            first[0].IsFavorite.Should().BeTrue();
            first[0].AllowedInRules.Should().Equal("Solo Queens");
            second.Should().BeEquivalentTo(first);
        }

        [Test]
        public void Search_blank_term_returns_empty_without_upstream_call()
        {
            _subject.Search("   ").Should().BeEmpty();
            _search.Calls.Should().Be(0);
        }

        [Test]
        public void Search_rate_limit_throws_after_window_cap()
        {
            for (var i = 0; i < 10; i++)
            {
                _subject.Search("term" + i);
            }

            Action act = () => _subject.Search("term-11");
            act.Should().Throw<DiscoverRateLimitedException>();
        }
    }
}
