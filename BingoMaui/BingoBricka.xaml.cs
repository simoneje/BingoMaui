using BingoMaui.Services;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Devices; // DeviceDisplay
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace BingoMaui
{
    public partial class BingoBricka : ContentPage
    {
        private string _gameId;
        private List<Challenge> _challenges = new();
        private string _inviteCode = string.Empty;

        // UserId (för pricklogik m.m.)
        private string _currentUserId;

        // ---- Layout/scroll parametrar ----
        private const int BaseVisibleCols = 5;    // så många kolumner får plats utan scroll (behåll looken)
        private const double TileSpacing = 5;     // matchar XAML Grid.Row/ColumnSpacing
        private const double GridSidePadding = 20; // BingoGrid.Padding left+right (10 + 10)

        private double _tileSize = 0;             // beräknas utifrån vybredd & BaseVisibleCols
        private bool _layoutReady = false;        // när vi har mått

        public BingoBricka(string gameId)
        {
            InitializeComponent();
            _gameId = gameId;

            // Reagera på storleksändring (rotation, fönsterändring)
            SizeChanged += OnPageSizeChanged;
        }
        // ====== Livscykel ======
        protected override async void OnAppearing()
        {
            base.OnAppearing();

            // 0) UserId (lokalt via din helper)
            _currentUserId = await BackendServices.GetUserIdAsync();

            // 1) Sätt tile size direkt (rendera utan att vänta på SizeChanged)
            EnsureTileSizeEarly();

            // 2) Rendera snabbt från cache
            var cachedGame = AccountServices.LoadGameFromCache(_gameId);
            if (cachedGame != null)
            {
                _inviteCode = cachedGame.InviteCode;
                _challenges = Converters.ConvertBingoCardsToChallenges(cachedGame.Cards);
                InviteCodeLabel.Text = _inviteCode;
                PopulateBingoGrid(_challenges);
            }

            // 3) Hämta färskt & uppdatera vid behov
            await WithBusy( async () =>
            {
                try
                {
                    var latestGame = await BackendServices.GameService.GetGameByIdAsync(_gameId);
                    if (latestGame == null) return;

                    bool shouldRefresh =
                        cachedGame == null ||
                        (cachedGame.Cards?.Count ?? 0) != (latestGame.Cards?.Count ?? 0) ||
                        !(cachedGame.Cards?.Select(c => c.CardId) ?? Enumerable.Empty<string>())
                            .SequenceEqual(latestGame.Cards?.Select(c => c.CardId) ?? Enumerable.Empty<string>());

                    if (shouldRefresh)
                    {
                        _challenges = Converters.ConvertBingoCardsToChallenges(latestGame.Cards);
                        PopulateBingoGrid(_challenges);
                    }

                    _inviteCode = latestGame.InviteCode;
                    InviteCodeLabel.Text = _inviteCode;

                    // 4) Uppdatera cache
                    AccountServices.SaveGameToCache(latestGame);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"🔌 Fel vid hämtning från backend: {ex.Message}");
                }
            });
        }
        // ====== Layout helpers ======
        private double CalcTileSizeFromWidth(double widthLogical)
        {
            var totalSpacing = TileSpacing * (BaseVisibleCols - 1);
            var usable = widthLogical - GridSidePadding - totalSpacing;
            var size = Math.Floor(usable / BaseVisibleCols);

            if (size < 60) size = 60;
            if (size > 220) size = 220;
            return size;
        }

        private void EnsureTileSizeEarly()
        {
            if (_layoutReady && _tileSize > 0) return;

            double w = BoardScroll?.Width ?? this.Width;

            if (w <= 0)
            {
                var di = DeviceDisplay.MainDisplayInfo;
                // px → dp (logiska punkter)
                w = di.Width / di.Density;
                if (w <= 0) w = 360; // sista nödfall
            }

            _tileSize = CalcTileSizeFromWidth(w);
            _layoutReady = true;
        }

        private void OnPageSizeChanged(object sender, EventArgs e)
        {
            if (BoardScroll?.Width > 0)
            {
                var size = CalcTileSizeFromWidth(BoardScroll.Width);
                if (Math.Abs(_tileSize - size) > 0.1)
                {
                    _tileSize = size;
                    _layoutReady = true;

                    if (_challenges.Count > 0)
                        PopulateBingoGrid(_challenges);
                }
            }
        }

        // ====== Rendering ======
        private async void PopulateBingoGrid(List<Challenge> challenges)
        {
            var totalSw = Stopwatch.StartNew();

            long validationMs = 0;
            long clearMs = 0;
            long definitionsMs = 0;
            long tileCreateMs = 0;
            long titleCreateMs = 0;
            long dotsCreateMs = 0;
            long gestureCreateMs = 0;
            long addToGridMs = 0;
            long batchYieldMs = 0;

            int createdTiles = 0;
            int createdDots = 0;
            int createdBadges = 0;
            int completedTiles = 0;

            try
            {
                var validationSw = Stopwatch.StartNew();

                if (BingoGrid == null || challenges == null || challenges.Count == 0)
                {
                    await DisplayAlert("Fel", "Inga utmaningar att visa.", "OK");
                    return;
                }

                if (_tileSize <= 0)
                    EnsureTileSizeEarly();

                validationSw.Stop();
                validationMs = validationSw.ElapsedMilliseconds;

                BingoGrid.BatchBegin();

                var clearSw = Stopwatch.StartNew();

                BingoGrid.Children.Clear();
                BingoGrid.RowDefinitions.Clear();
                BingoGrid.ColumnDefinitions.Clear();

                clearSw.Stop();
                clearMs = clearSw.ElapsedMilliseconds;

                int totalItems = challenges.Count;
                int gridSize = (int)Math.Ceiling(Math.Sqrt(totalItems));

                var definitionsSw = Stopwatch.StartNew();

                for (int r = 0; r < gridSize; r++)
                    BingoGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_tileSize) });

                for (int c = 0; c < gridSize; c++)
                    BingoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_tileSize) });

                definitionsSw.Stop();
                definitionsMs = definitionsSw.ElapsedMilliseconds;

                const int chunk = 1000;

                for (int i = 0; i < totalItems; i++)
                {
                    var tileSw = Stopwatch.StartNew();

                    var challenge = challenges[i];
                    int row = i / gridSize;
                    int col = i % gridSize;

                    var tileContainer = new ContentView
                    {
                        WidthRequest = _tileSize,
                        HeightRequest = _tileSize,
                        Padding = 0
                    };

                    var tileGrid = new Grid
                    {
                        BackgroundColor = Colors.Purple,
                        Padding = 6,
                        RowDefinitions =
                {
                    new RowDefinition { Height = GridLength.Star },
                    new RowDefinition { Height = GridLength.Auto },
                }
                    };

                    tileSw.Stop();
                    tileCreateMs += tileSw.ElapsedMilliseconds;

                    var titleSw = Stopwatch.StartNew();

                    var titleLabel = new Label
                    {
                        Text = challenge.Title ?? "Okänd utmaning",
                        FontSize = CalculateFontSize(challenge.Title),
                        TextColor = Colors.White,
                        HorizontalOptions = LayoutOptions.Center,
                        VerticalOptions = LayoutOptions.Center,
                        LineBreakMode = LineBreakMode.WordWrap,
                        HorizontalTextAlignment = TextAlignment.Center,
                        MaxLines = 4
                    };

                    tileGrid.Add(titleLabel, 0, 0);

                    titleSw.Stop();
                    titleCreateMs += titleSw.ElapsedMilliseconds;

                    var dotsSw = Stopwatch.StartNew();

                    if (challenge.CompletedBy != null && challenge.CompletedBy.Count > 0)
                    {
                        completedTiles++;

                        var completions = challenge.CompletedBy;
                        var dotsGrid = new Grid
                        {
                            HorizontalOptions = LayoutOptions.Center,
                            VerticalOptions = LayoutOptions.Center,
                            Padding = 0
                        };

                        var myId = !string.IsNullOrEmpty(_currentUserId)
                            ? _currentUserId
                            : App.CurrentUserProfile?.UserId;

                        var myCompletion = completions.FirstOrDefault(c => c.PlayerId == myId);
                        int totalCount = completions.Count;
                        bool isMine = myCompletion != null;

                        if (totalCount > 4)
                        {
                            int colDot = 0;

                            if (isMine)
                            {
                                dotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                                var myDot = new BoxView
                                {
                                    WidthRequest = 10,
                                    HeightRequest = 10,
                                    CornerRadius = 5,
                                    BackgroundColor = Color.FromArgb(myCompletion.UserColor ?? "#FFFFFF"),
                                    Margin = new Thickness(1)
                                };

                                dotsGrid.Add(myDot, colDot++, 0);
                                createdDots++;
                            }

                            var remaining = isMine ? totalCount - 1 : totalCount;

                            dotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                            var badge = new Frame
                            {
                                BackgroundColor = Colors.Black.WithAlpha(0.6f),
                                CornerRadius = 6,
                                Padding = new Thickness(6, 2),
                                Content = new Label
                                {
                                    Text = $"+{remaining}",
                                    TextColor = Colors.White,
                                    FontSize = 10,
                                    HorizontalTextAlignment = TextAlignment.Center
                                },
                                VerticalOptions = LayoutOptions.Center,
                                HorizontalOptions = LayoutOptions.Center,
                                HasShadow = false
                            };

                            var badgeTap = new TapGestureRecognizer
                            {
                                Command = new Command(async () =>
                                {
                                    await ShowAllCompletedPlayers(completions);
                                })
                            };

                            badge.GestureRecognizers.Add(badgeTap);
                            dotsGrid.Add(badge, colDot, 0);
                            createdBadges++;
                        }
                        else
                        {
                            int col2 = 0;

                            foreach (var c in completions)
                            {
                                dotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                                var dot = new BoxView
                                {
                                    WidthRequest = 10,
                                    HeightRequest = 10,
                                    CornerRadius = 5,
                                    BackgroundColor = Color.FromArgb(c.UserColor ?? "#FFFFFF"),
                                    Margin = new Thickness(1)
                                };

                                dotsGrid.Add(dot, col2++, 0);
                                createdDots++;
                            }
                        }

                        tileGrid.Add(dotsGrid, 0, 1);
                    }

                    dotsSw.Stop();
                    dotsCreateMs += dotsSw.ElapsedMilliseconds;

                    var gestureSw = Stopwatch.StartNew();

                    var tapGesture = new TapGestureRecognizer();
                    tapGesture.Tapped += async (sender, args) =>
                    {
                        if (!string.IsNullOrEmpty(_gameId))
                        {
                            var page = new ChallengeDetails(_gameId, challenge);
                            await Navigation.PushAsync(page);
                        }
                    };

                    tileGrid.GestureRecognizers.Add(tapGesture);

                    gestureSw.Stop();
                    gestureCreateMs += gestureSw.ElapsedMilliseconds;

                    var addSw = Stopwatch.StartNew();

                    tileContainer.Content = tileGrid;
                    BingoGrid.Add(tileContainer, col, row);
                    createdTiles++;

                    addSw.Stop();
                    addToGridMs += addSw.ElapsedMilliseconds;

                    if ((i + 1) % chunk == 0)
                    {
                        var batchSw = Stopwatch.StartNew();

                        BingoGrid.BatchCommit();
                        await Task.Yield();
                        BingoGrid.BatchBegin();

                        batchSw.Stop();
                        batchYieldMs += batchSw.ElapsedMilliseconds;
                    }
                }

                var finalBatchSw = Stopwatch.StartNew();
                BingoGrid.BatchCommit();
                finalBatchSw.Stop();
                batchYieldMs += finalBatchSw.ElapsedMilliseconds;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Fel vid generering av bingobricka: {ex.Message}");
                await DisplayAlertAsync("Fel", "Kunde inte bygga bingobrickan.", "OK");
            }
            finally
            {
                totalSw.Stop();

                Console.WriteLine("========== ⏱️ PopulateBingoGrid PERF ==========");
                Console.WriteLine($"⏱️ Total tid: {totalSw.ElapsedMilliseconds} ms");
                Console.WriteLine($"⏱️ Validation/setup: {validationMs} ms");
                Console.WriteLine($"⏱️ Clear grid: {clearMs} ms");
                Console.WriteLine($"⏱️ Row/Column definitions: {definitionsMs} ms");
                Console.WriteLine($"⏱️ Tile container/grid create: {tileCreateMs} ms");
                Console.WriteLine($"⏱️ Title labels: {titleCreateMs} ms");
                Console.WriteLine($"⏱️ Dots/badges: {dotsCreateMs} ms");
                Console.WriteLine($"⏱️ Gestures: {gestureCreateMs} ms");
                Console.WriteLine($"⏱️ Add to BingoGrid: {addToGridMs} ms");
                Console.WriteLine($"⏱️ Batch/Yield: {batchYieldMs} ms");
                Console.WriteLine($"📦 Challenges: {challenges?.Count ?? 0}");
                Console.WriteLine($"📦 Tiles created: {createdTiles}");
                Console.WriteLine($"📦 Tiles with completed players: {completedTiles}");
                Console.WriteLine($"📦 Dots created: {createdDots}");
                Console.WriteLine($"📦 Badges created: {createdBadges}");
                Console.WriteLine("==============================================");
            }
        }
        //private async void PopulateBingoGrid(List<Challenge> challenges)
        //{
        //    var sw = Stopwatch.StartNew();
        //    try
        //    {
        //        if (BingoGrid == null || challenges == null || challenges.Count == 0)
        //        {
        //            await DisplayAlert("Fel", "Inga utmaningar att visa.", "OK");
        //            return;
        //        }

        //        if (_tileSize <= 0)
        //            EnsureTileSizeEarly();

        //        // Batcha för mindre layout thrash
        //        BingoGrid.BatchBegin();

        //        BingoGrid.Children.Clear();
        //        BingoGrid.RowDefinitions.Clear();
        //        BingoGrid.ColumnDefinitions.Clear();

        //        int totalItems = challenges.Count;
        //        int gridSize = (int)Math.Ceiling(Math.Sqrt(totalItems)); // NxN

        //        for (int r = 0; r < gridSize; r++)
        //            BingoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        //        for (int c = 0; c < gridSize; c++)
        //            BingoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        //        const int chunk = 50; // släpp igenom UI var 25:e ruta

        //        for (int i = 0; i < totalItems; i++)
        //        {
        //            var challenge = challenges[i];
        //            int row = i / gridSize;
        //            int col = i % gridSize;

        //            var tileContainer = new ContentView
        //            {
        //                WidthRequest = _tileSize,
        //                HeightRequest = _tileSize,
        //                Padding = 0
        //            };

        //            var tileGrid = new Grid
        //            {
        //                BackgroundColor = Colors.Purple,
        //                Padding = 6,
        //                RowDefinitions =
        //                {
        //                    new RowDefinition { Height = GridLength.Star },
        //                    new RowDefinition { Height = GridLength.Auto },
        //                }
        //            };

        //            // Titel
        //            var titleLabel = new Label
        //            {
        //                Text = challenge.Title ?? "Okänd utmaning",
        //                FontSize = CalculateFontSize(challenge.Title),
        //                TextColor = Colors.White,
        //                HorizontalOptions = LayoutOptions.Center,
        //                VerticalOptions = LayoutOptions.Center,
        //                LineBreakMode = LineBreakMode.WordWrap,
        //                HorizontalTextAlignment = TextAlignment.Center,
        //                MaxLines = 4
        //            };
        //            tileGrid.Add(titleLabel, 0, 0);

        //            // Prickar / +X
        //            if (challenge.CompletedBy != null && challenge.CompletedBy.Count > 0)
        //            {
        //                var completions = challenge.CompletedBy;
        //                var dotsGrid = new Grid
        //                {
        //                    HorizontalOptions = LayoutOptions.Center,
        //                    VerticalOptions = LayoutOptions.Center,
        //                    Padding = 0
        //                };

        //                var myId = !string.IsNullOrEmpty(_currentUserId)
        //                    ? _currentUserId
        //                    : App.CurrentUserProfile?.UserId;

        //                var myCompletion = completions.FirstOrDefault(c => c.PlayerId == myId);
        //                int totalCount = completions.Count;
        //                bool isMine = myCompletion != null;

        //                if (totalCount > 4)
        //                {
        //                    int colDot = 0;

        //                    if (isMine)
        //                    {
        //                        dotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        //                        var myDot = new BoxView
        //                        {
        //                            WidthRequest = 10,
        //                            HeightRequest = 10,
        //                            CornerRadius = 5,
        //                            BackgroundColor = Color.FromArgb(myCompletion.UserColor ?? "#FFFFFF"),
        //                            Margin = new Thickness(1)
        //                        };

        //                        dotsGrid.Add(myDot, colDot++, 0);
        //                    }

        //                    var remaining = isMine ? totalCount - 1 : totalCount;

        //                    dotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        //                    var badge = new Frame
        //                    {
        //                        BackgroundColor = Colors.Black.WithAlpha(0.6f),
        //                        CornerRadius = 6,
        //                        Padding = new Thickness(6, 2),
        //                        Content = new Label
        //                        {
        //                            Text = $"+{remaining}",
        //                            TextColor = Colors.White,
        //                            FontSize = 10,
        //                            HorizontalTextAlignment = TextAlignment.Center
        //                        },
        //                        VerticalOptions = LayoutOptions.Center,
        //                        HorizontalOptions = LayoutOptions.Center,
        //                        HasShadow = false
        //                    };

        //                    var tap = new TapGestureRecognizer
        //                    {
        //                        Command = new Command(async () =>
        //                        {
        //                            await ShowAllCompletedPlayers(completions);
        //                        })
        //                    };
        //                    badge.GestureRecognizers.Add(tap);

        //                    dotsGrid.Add(badge, colDot, 0);
        //                }
        //                else
        //                {
        //                    int col2 = 0;
        //                    foreach (var c in completions)
        //                    {
        //                        dotsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        //                        var dot = new BoxView
        //                        {
        //                            WidthRequest = 10,
        //                            HeightRequest = 10,
        //                            CornerRadius = 5,
        //                            BackgroundColor = Color.FromArgb(c.UserColor ?? "#FFFFFF"),
        //                            Margin = new Thickness(1)
        //                        };

        //                        dotsGrid.Add(dot, col2++, 0);
        //                    }
        //                }

        //                tileGrid.Add(dotsGrid, 0, 1);
        //            }

        //            // Tap på hela rutan → ChallengeDetails med CardId
        //            var tapGesture = new TapGestureRecognizer();
        //            tapGesture.Tapped += async (sender, args) =>
        //            {
        //                if (!string.IsNullOrEmpty(_gameId))
        //                {
        //                    var page = new ChallengeDetails(_gameId, challenge);
        //                    await Navigation.PushAsync(page);
        //                }
        //            };
        //            tileGrid.GestureRecognizers.Add(tapGesture);

        //            tileContainer.Content = tileGrid;
        //            BingoGrid.Add(tileContainer, col, row);

        //            if ((i + 1) % chunk == 0)
        //            {
        //                BingoGrid.BatchCommit();
        //                await Task.Yield();      // släpp igenom UI rendering
        //                BingoGrid.BatchBegin();
        //            }
        //        }

        //        BingoGrid.BatchCommit();
        //    }
        //    catch (Exception ex)
        //    {
        //        Console.WriteLine($"Fel vid generering av bingobricka: {ex.Message}");
        //        await DisplayAlertAsync("Fel", "Kunde inte bygga bingobrickan.", "OK");
        //    }
        //    finally
        //    {
        //        sw.Stop();
        //        Console.WriteLine($"⏱️ PopulateBingoGrid totalt tog {sw.ElapsedMilliseconds} ms. Antal challenges: {challenges?.Count ?? 0}");
        //    }
        //}

        // ====== Övriga befintliga handlers ======
        private double CalculateFontSize(string text)
        {
            if (string.IsNullOrEmpty(text)) return 12;
            if (text.Length > 30) return 8;
            if (text.Length > 20) return 10;
            return 12;
        }
        private async Task WithBusy(Func<Task> op)
        {
            try { IsBusy = true; await op(); }
            finally { IsBusy = false; }
        }

        private async Task ShowAllCompletedPlayers(List<CompletedInfo> completedList)
        {
            string playerNames = string.Join("\n", completedList.Select(c =>
                $"{c.Nickname} ({c.UserColor})"));

            await Application.Current.MainPage.DisplayAlert("Spelare som klarat denna:", playerNames, "OK");
        }

        private async void OnGameSettingsClicked(object sender, EventArgs e)
        {
            try
            {
                var game = await BackendServices.GameService.GetGameByIdAsync(_gameId);
                if (game == null)
                {
                    await DisplayAlert("Fel", "Kunde inte hämta spelet.", "OK");
                    return;
                }

                await Navigation.PushAsync(new GameSettings(_gameId, game.PlayerInfo));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Fel vid navigering till inställningar: {ex.Message}");
                await DisplayAlert("Fel", "Kunde inte öppna inställningar för spelet.", "OK");
            }
        }

        private async void OnShowLeaderboardClicked(object sender, EventArgs e)
        {
            await Navigation.PushAsync(new BingoMaui.Leaderboard(_gameId));
        }

        private async void OnToggleCommentsClicked(object sender, EventArgs e)
        {
            await Navigation.PushModalAsync(new CommentModal(_gameId));
        }
    }
}
