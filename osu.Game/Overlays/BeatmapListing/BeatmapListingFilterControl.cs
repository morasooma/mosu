// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Effects;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Localisation;
using osu.Framework.Logging;
using osu.Framework.Threading;
using osu.Game.Beatmaps.Drawables.Cards;
using osu.Game.Configuration;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Graphics.Containers;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Resources.Localisation.Web;
using osu.Game.Rulesets;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Overlays.BeatmapListing
{
    public partial class BeatmapListingFilterControl : CompositeDrawable
    {
        /// <summary>
        /// Fired when a search finishes.
        /// </summary>
        public Action<SearchResult> SearchFinished;

        /// <summary>
        /// Fired when search criteria change.
        /// </summary>
        public Action SearchStarted;

        /// <summary>
        /// Any time the search text box receives key events (even while masked).
        /// </summary>
        public Action TypingStarted;

        /// <summary>
        /// True when pagination has reached the end of available results.
        /// </summary>
        private bool noMoreResults;

        /// <summary>
        /// The current page fetched of results (zero index).
        /// </summary>
        public int CurrentPage { get; private set; }

        /// <summary>
        /// The currently selected <see cref="BeatmapCardSize"/>.
        /// </summary>
        public IBindable<BeatmapCardSize> CardSize => cardSize;

        private readonly Bindable<BeatmapCardSize> cardSize = new Bindable<BeatmapCardSize>();

        private readonly BeatmapListingSearchControl searchControl;
        private readonly BeatmapListingSortTabControl sortControl;
        private readonly Box sortControlBackground;
        private IBindable<Colour4> themeColour = null!;
        private bool headerBlockInitialisedThisFrame;
        private bool firstHeaderUpdate = true;

        private ScheduledDelegate queryChangedDebounce;

        private readonly OsuTextFlowContainer catalogueStatus;
        private readonly Bindable<BeatmapCatalogueSource> selectedCatalogue = new Bindable<BeatmapCatalogueSource>();
        private BeatmapCatalogueSource? sessionCatalogue;
        private int filteredEmptyPages;
        private SearchBeatmapSetsRequest getSetsRequest;
        private SearchBeatmapSetsResponse lastResponse;
        private bool lastPageHadResults;
        private bool searchEnabled = true;
        private bool searchPending;

        /// <summary>Hidden overlays retain search criteria, but never fetch or paginate.</summary>
        public bool SearchEnabled
        {
            get => searchEnabled;
            set
            {
                if (searchEnabled == value)
                    return;
                searchEnabled = value;
                if (!value)
                {
                    bool interrupted = getSetsRequest != null || queryChangedDebounce != null;
                    queryChangedDebounce?.Cancel();
                    queryChangedDebounce = null;
                    var request = getSetsRequest;
                    getSetsRequest = null;
                    request?.Cancel();
                    searchPending |= interrupted;
                }
                else if (searchPending || lastResponse == null)
                    queueUpdateSearch();
            }
        }

        [Resolved]
        private IAPIProvider api { get; set; }

        [Resolved]
        private IBeatmapApiProvider beatmapApi { get; set; }

        private IBindable<APIUser> apiUser;

        public BeatmapListingFilterControl()
        {
            RelativeSizeAxes = Axes.X;
            AutoSizeAxes = Axes.Y;

            InternalChild = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 10),
                Children = new Drawable[]
                {
                    new HeaderLoadBlock(admitHeaderBlock)
                    {
                        Depth = -1,
                        Child = new FormEnumDropdown<BeatmapCatalogueSource>
                        {
                            Caption = global::osu.Game.Localisation.ClientTranslationStrings.J3882,
                            Current = { BindTarget = selectedCatalogue },
                        },
                    },
                    new HeaderLoadBlock(admitHeaderBlock)
                    {
                        Child = catalogueStatus = new OsuTextFlowContainer(t => t.Font = osu.Game.Graphics.OsuFont.GetFont(size: 16))
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Text = global::osu.Game.Localisation.ClientTranslationStrings.J3883,
                        },
                    },
                    new Container
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Masking = true,
                        EdgeEffect = new EdgeEffectParameters
                        {
                            Colour = Color4.Black.Opacity(0.25f),
                            Type = EdgeEffectType.Shadow,
                            Radius = 3,
                            Offset = new Vector2(0f, 1f),
                        },
                        Child = searchControl = new BeatmapListingSearchControl
                        {
                            TypingStarted = () => TypingStarted?.Invoke(),
                            FiltersLoaded = () => { resetSortControl(); queueUpdateSearch(); }
                        }
                    },
                    new HeaderLoadBlock(admitHeaderBlock)
                    {
                        Child = new Container
                        {
                            RelativeSizeAxes = Axes.X,
                            Height = 40,
                            Children = new Drawable[]
                            {
                                sortControlBackground = new Box
                                {
                                    RelativeSizeAxes = Axes.Both
                                },
                                sortControl = new BeatmapListingSortTabControl
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    Margin = new MarginPadding { Left = 20 }
                                },
                                new BeatmapListingCardSizeTabControl
                                {
                                    Anchor = Anchor.CentreRight,
                                    Origin = Anchor.CentreRight,
                                    Margin = new MarginPadding { Right = 20 },
                                    Current = { BindTarget = CardSize }
                                }
                            }
                        }
                    }
                }
            };
        }

        // These blocks are already dependency-loaded. Bound only their first
        // LoadComplete/layout; search and its focused text box stay attached
        // from the start, and loaded controls keep their ordinary Update path.
        internal partial class HeaderLoadBlock : Container
        {
            private readonly Func<bool> admit;

            public HeaderLoadBlock(Func<bool> admit)
            {
                this.admit = admit;
                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;
            }

            public override bool UpdateSubTree()
            {
                if (!IsLoaded && LoadState == LoadState.Ready && !admit())
                    return false;
                return base.UpdateSubTree();
            }
        }

        private bool admitHeaderBlock()
        {
            if (headerBlockInitialisedThisFrame)
                return false;
            headerBlockInitialisedThisFrame = true;
            return true;
        }

        protected override void Update()
        {
            base.Update();
            // Leave the first frame to the surrounding overlay/search skeleton.
            headerBlockInitialisedThisFrame = firstHeaderUpdate;
            firstHeaderUpdate = false;
        }

        [Resolved]
        private OsuConfigManager config { get; set; }

        [BackgroundDependencyLoader]
        private void load(OverlayColourProvider colourProvider, IAPIProvider api)
        {
            themeColour = colourProvider.GetColourBindable(OverlayColour.Background4);
            themeColour.BindValueChanged(colour => sortControlBackground.Colour = colour.NewValue, true);

            // Populate the configured catalogue's initial tabs on the loader,
            // before the first visible Update/layout. Search still waits for
            // every staged filter's LoadComplete and its final defaults.
            config.BindWith(OsuSetting.BeatmapListingCardSize, cardSize);
            config.BindWith(OsuSetting.BeatmapCatalogueSource, selectedCatalogue);
            resetSortControl();
        }

        public void Search(string query)
            => Schedule(() => searchControl.Query.Value = query);

        public void FilterGenre(SearchGenre genre)
            => Schedule(() => searchControl.Genre.Value = genre);

        public void FilterLanguage(SearchLanguage language)
            => Schedule(() => searchControl.Language.Value = language);

        public void FilterRuleset(RulesetInfo ruleset)
            => Schedule(() => searchControl.Ruleset.Value = ruleset);

        protected override void LoadComplete()
        {
            base.LoadComplete();

            selectedCatalogue.BindValueChanged(_ =>
            {
                sessionCatalogue = null;
                resetSortControl();
                queueUpdateSearch();
            });
            resetSortControl();

            searchControl.Query.BindValueChanged(_ =>
            {
                resetSortControl();
                queueUpdateSearch(true);
            });

            searchControl.Category.BindValueChanged(_ =>
            {
                resetSortControl();
                queueUpdateSearch();
            });

            searchControl.General.CollectionChanged += (_, _) => queueUpdateSearch();
            searchControl.Ruleset.BindValueChanged(_ => { resetSortControl(); queueUpdateSearch(); });
            searchControl.Genre.BindValueChanged(_ => queueUpdateSearch());
            searchControl.Language.BindValueChanged(_ => queueUpdateSearch());
            searchControl.Extra.CollectionChanged += (_, _) => { resetSortControl(); queueUpdateSearch(); };
            searchControl.Ranks.CollectionChanged += (_, _) => queueUpdateSearch();
            searchControl.Played.BindValueChanged(_ => queueUpdateSearch());
            searchControl.ExplicitContent.BindValueChanged(_ => queueUpdateSearch());

            sortControl.Current.BindValueChanged(_ => queueUpdateSearch());
            sortControl.SortDirection.BindValueChanged(_ => queueUpdateSearch());

            apiUser = api.LocalUser.GetBoundCopy();
            apiUser.BindValueChanged(_ => queueUpdateSearch());
        }

        public void TakeFocus() => searchControl.TakeFocus();

        /// <summary>
        /// Fetch the next page of results. May result in a no-op if a fetch is already in progress, or if there are no results left.
        /// </summary>
        public void FetchNextPage()
        {
            // Hidden catalogues must not create cards/network traffic in the background.
            if (!SearchEnabled || !searchControl.FiltersReady)
                return;

            // there may be no results left.
            if (noMoreResults)
                return;

            // there may already be an active request.
            if (getSetsRequest != null)
                return;

            if (lastPageHadResults)
                CurrentPage++;

            performRequest();
        }

        private void resetSortControl()
        {
            bool exclusive = !Online.MosuServerEnvironment.IsThirdPartyServer
                             && (searchControl.Ruleset.Value?.OnlineID == 10 || searchControl.Extra.Contains(SearchExtra.ServerExclusive));
            var effectiveCatalogue = exclusive
                ? BeatmapCatalogueSource.Official
                : Online.MosuServerEnvironment.ResolveCatalogueSource(selectedCatalogue.Value);
            sortControl.SetCatalogue(effectiveCatalogue,
                searchControl.Category.Value, !string.IsNullOrEmpty(searchControl.Query.Value));
        }

        private void queueUpdateSearch(bool queryTextChanged = false)
        {
            SearchStarted?.Invoke();

            resetSearch();

            searchPending = true;
            if (!SearchEnabled || !api.IsLoggedIn || !searchControl.FiltersReady)
                return;

            queryChangedDebounce = Scheduler.AddDelayed(() =>
            {
                queryChangedDebounce = null;
                if (!SearchEnabled)
                    return;
                searchPending = false;
                resetSearch();
                FetchNextPage();
            }, queryTextChanged ? 500 : 100);
        }

        private void performRequest()
        {
            var request = getSetsRequest = new SearchBeatmapSetsRequest(
                searchControl.Query.Value,
                searchControl.Ruleset.Value,
                lastResponse?.Cursor,
                searchControl.General,
                searchControl.Category.Value,
                sortControl.Current.Value,
                sortControl.SortDirection.Value,
                searchControl.Genre.Value,
                searchControl.Language.Value,
                searchControl.Extra,
                searchControl.Ranks,
                searchControl.Played.Value,
                searchControl.ExplicitContent.Value)
            {
                CatalogueSource = sessionCatalogue ?? Online.MosuServerEnvironment.ResolveCatalogueSource(selectedCatalogue.Value),
            };
            catalogueStatus.Text = request.ServerExclusiveOnly ? global::osu.Game.Localisation.ClientTranslationStrings.J3884
                : global::osu.Game.Localisation.ClientTranslationStrings.FormatJ3885(request.EffectiveCatalogueSource);

            request.Success += response =>
            {
                // Requests may complete after being cancelled by a subsequent search. In that case,
                // getSetsRequest is either null or refers to the newer request, and this result must not
                // affect the current search.
                if (!ReferenceEquals(getSetsRequest, request))
                    return;

                sessionCatalogue = request.ActualCatalogueSource;
                catalogueStatus.Text = request.ServerExclusiveOnly ? global::osu.Game.Localisation.ClientTranslationStrings.J3884
                    : global::osu.Game.Localisation.ClientTranslationStrings.FormatJ3886(request.ActualCatalogueSource?.ToString() ?? "osu!");
                var sets = response.BeatmapSets.ToList();
                bool serverExclusiveOnly = request.ServerExclusiveOnly;

                // If the previous request returned a null cursor, the API is indicating we can't paginate further (maybe there are no more beatmaps left).
                if ((sets.Count == 0 && request.ActualCatalogueSource is null or BeatmapCatalogueSource.Server) || response.Cursor == null)
                    noMoreResults = true;

                if (CurrentPage == 0)
                    searchControl.BeatmapSet = sets.FirstOrDefault();

                // Pagination only needs cursor and cardinality. Do not retain
                // the deserialised last page alongside the listing's disk store.
                lastPageHadResults = sets.Count > 0;
                lastResponse = new SearchBeatmapSetsResponse { Cursor = response.Cursor, Total = response.Total, BeatmapSets = Array.Empty<APIBeatmapSet>() };
                getSetsRequest = null;

                // check if a non-supporter used supporter-only filters
                APIUser searchUser = !serverExclusiveOnly && request.EffectiveCatalogueSource == BeatmapCatalogueSource.Official && beatmapApi.OfficialApi?.IsAvailable == true
                    ? beatmapApi.OfficialApi.LocalUser.Value
                    : api.LocalUser.Value;

                if ((serverExclusiveOnly || request.UsesServerApi) && !(searchUser?.IsSupporter ?? false))
                {
                    List<LocalisableString> filters = new List<LocalisableString>();

                    if (searchControl.Played.Value != SearchPlayed.Any)
                        filters.Add(BeatmapsStrings.ListingSearchFiltersPlayed);

                    if (searchControl.Ranks.Any())
                        filters.Add(BeatmapsStrings.ListingSearchFiltersRank);

                    if (filters.Any())
                    {
                        var supporterOnlyFilters = SearchResult.SupporterOnlyFilters(filters);
                        SearchFinished?.Invoke(supporterOnlyFilters);
                        return;
                    }
                }

                if (sets.Count == 0 && response.Cursor != null && request.ActualCatalogueSource is not (null or BeatmapCatalogueSource.Server))
                {
                    // NSFW post-filtering can hide a whole raw page. Keep its cursor,
                    // but do not fan out immediately through arbitrarily many hidden pages.
                    if (++filteredEmptyPages >= 3)
                    {
                        noMoreResults = true;
                        const string message = "В первых трёх страницах нет карт по выбранным условиям. Это не весь каталог: уточните запрос или выберите другое зеркало.";
                        catalogueStatus.Text = message;
                        SearchFinished?.Invoke(SearchResult.ErrorReturned(message));
                        return;
                    }
                    queryChangedDebounce = Scheduler.AddDelayed(() =>
                    {
                        queryChangedDebounce = null;
                        FetchNextPage();
                    }, 750);
                    return;
                }
                filteredEmptyPages = 0;
                var resultsReturned = SearchResult.ResultsReturned(sets);
                SearchFinished?.Invoke(resultsReturned);
            };

            request.Failure += e =>
            {
                if (!ReferenceEquals(getSetsRequest, request))
                    return;

                if (e is not OperationCanceledException)
                    Logger.Error(e, "SearchBeatmapSetsRequest failed");

                getSetsRequest = null;
                noMoreResults = true;
                catalogueStatus.Text = "Ошибка каталога: " + e.Message;
                SearchFinished?.Invoke(SearchResult.ErrorReturned(e.Message));
            };
            beatmapApi.Queue(request);
        }

        private void resetSearch()
        {
            noMoreResults = false;
            CurrentPage = 0;

            lastResponse = null;
            lastPageHadResults = false;
            sessionCatalogue = null;
            filteredEmptyPages = 0;

            getSetsRequest?.Cancel();
            getSetsRequest = null;

            queryChangedDebounce?.Cancel();
            queryChangedDebounce = null;
        }

        protected override void Dispose(bool isDisposing)
        {
            resetSearch();

            base.Dispose(isDisposing);
        }

        /// <summary>
        /// Indicates the type of result of a user-requested beatmap search.
        /// </summary>
        public enum SearchResultType
        {
            /// <summary>
            /// Actual results have been returned from API.
            /// </summary>
            ResultsReturned,

            /// <summary>
            /// The user is not a supporter, but used supporter-only search filters.
            /// </summary>
            SupporterOnlyFilters,
            Error,
        }

        /// <summary>
        /// Describes the result of a user-requested beatmap search.
        /// </summary>
        public struct SearchResult
        {
            public SearchResultType Type { get; private set; }

            /// <summary>
            /// Contains the beatmap sets returned from API.
            /// Valid for read if and only if <see cref="Type"/> is <see cref="SearchResultType.ResultsReturned"/>.
            /// </summary>
            public List<APIBeatmapSet> Results { get; private set; }

            public string ErrorMessage { get; private set; }

            public static SearchResult ErrorReturned(string message) => new SearchResult { Type = SearchResultType.Error, ErrorMessage = message };

            /// <summary>
            /// Contains the names of supporter-only filters requested by the user.
            /// Valid for read if and only if <see cref="Type"/> is <see cref="SearchResultType.SupporterOnlyFilters"/>.
            /// </summary>
            public List<LocalisableString> SupporterOnlyFiltersUsed { get; private set; }

            public static SearchResult ResultsReturned(List<APIBeatmapSet> results) => new SearchResult
            {
                Type = SearchResultType.ResultsReturned,
                Results = results,
            };

            public static SearchResult SupporterOnlyFilters(List<LocalisableString> filters) => new SearchResult
            {
                Type = SearchResultType.SupporterOnlyFilters,
                SupporterOnlyFiltersUsed = filters
            };
        }
    }
}
