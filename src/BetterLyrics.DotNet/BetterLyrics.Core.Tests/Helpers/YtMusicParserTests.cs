using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models.Music;
using System.Text.Json;

namespace BetterLyrics.Core.Tests.Helpers;

/// <summary>Shapes below follow real YouTube Music (InnerTube) responses, trimmed to the fields the parser reads.</summary>
[TestClass]
public class YtMusicParserTests
{
    private static JsonElement J(string json, params (string Token, string Value)[] parts)
    {
        foreach (var (token, value) in parts) json = json.Replace(token, value);
        json = json.Replace("%THUMBS%", Thumbs);
        return JsonDocument.Parse(json).RootElement;
    }

    private const string Thumbs = """
        {"musicThumbnailRenderer":{"thumbnail":{"thumbnails":[{"url":"https://i/60.jpg","width":60},{"url":"https://i/120.jpg","width":120},{"url":"https://i/544.jpg","width":544}]}}}
        """;

    private static string Artist(string name, string id) => """
        {"text":"%N%","navigationEndpoint":{"browseEndpoint":{"browseId":"%ID%","browseEndpointContextSupportedConfigs":{"browseEndpointContextMusicConfig":{"pageType":"MUSIC_PAGE_TYPE_ARTIST"}}}}}
        """.Replace("%N%", name).Replace("%ID%", id);

    private static string SongRow(string title, string videoId, string secondLineRuns, string? duration = null)
    {
        var fixedColumns = duration == null ? string.Empty : """
            ,"fixedColumns":[{"musicResponsiveListItemFixedColumnRenderer":{"text":{"runs":[{"text":"%D%"}]}}}]
            """.Replace("%D%", duration);
        return """
            {"musicResponsiveListItemRenderer":{
              "thumbnail":%THUMBS%,
              "overlay":{"musicItemThumbnailOverlayRenderer":{"content":{"musicPlayButtonRenderer":{"playNavigationEndpoint":{"watchEndpoint":{"videoId":"%V%","playlistId":"PL1"}}}}}},
              "flexColumns":[
                {"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[{"text":"%T%"}]}}},
                {"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[%L2%]}}}
              ]%FIXED%,
              "playlistItemData":{"videoId":"%V%"}
            }}
            """.Replace("%T%", title).Replace("%V%", videoId).Replace("%L2%", secondLineRuns).Replace("%FIXED%", fixedColumns);
    }

    private static string Card(string title, string browseId, string subtitle) => """
        {"musicTwoRowItemRenderer":{
          "thumbnailRenderer":%THUMBS%,
          "title":{"runs":[{"text":"%T%"}]},
          "subtitle":{"runs":[{"text":"%S%"}]},
          "navigationEndpoint":{"browseEndpoint":{"browseId":"%B%"}}
        }}
        """.Replace("%T%", title).Replace("%S%", subtitle).Replace("%B%", browseId);

    [TestMethod]
    public void Home_feed_has_mood_chips_list_and_card_shelves()
    {
        var root = J("""
            {"contents":{"singleColumnBrowseResultsRenderer":{"tabs":[{"tabRenderer":{"content":{"sectionListRenderer":{
              "contents":[
                {"musicCarouselShelfRenderer":{
                  "header":{"musicCarouselShelfBasicHeaderRenderer":{"title":{"runs":[{"text":"빠른 선곡"}]},
                    "moreContentButton":{"buttonRenderer":{"text":{"runs":[{"text":"모두 재생"}]},"navigationEndpoint":{"watchPlaylistEndpoint":{"playlistId":"RDAMPLquick","params":"wAEB"}}}}}},
                  "contents":[%R1%,%R2%]}},
                {"musicCarouselShelfRenderer":{
                  "header":{"musicCarouselShelfBasicHeaderRenderer":{"title":{"runs":[{"text":"나를 위한 믹스"}]},
                    "moreContentButton":{"buttonRenderer":{"navigationEndpoint":{"browseEndpoint":{"browseId":"FEmusic_mixed_for_you","params":"p1"}}}}}},
                  "contents":[%C1%,%C2%]}}
              ],
              "header":{"chipCloudRenderer":{"chips":[
                {"chipCloudChipRenderer":{"text":{"runs":[{"text":"기분 전환"}]},"navigationEndpoint":{"browseEndpoint":{"browseId":"FEmusic_home","params":"m1"}}}},
                {"chipCloudChipRenderer":{"text":{"runs":[{"text":"집중"}]},"navigationEndpoint":{"browseEndpoint":{"browseId":"FEmusic_home","params":"m2"}}}}
              ]}}
            }}}}]}}}
            """,
            ("%R1%", SongRow("Neon Harbor", "v1", Artist("Lumen Drive", "UCa"))),
            ("%R2%", SongRow("Static Bloom", "v2", Artist("The Quiet Hours", "UCb"))),
            ("%C1%", Card("나를 위한 믹스 1", "VLRDTMAK5uy_mix1", "Mira Sol, Lumen Drive 외")),
            ("%C2%", Card("디스커버 믹스", "VLRDTMAK5uy_mix2", "새로운 곡")));

        var page = YtMusicParser.ParsePage(root);

        Assert.AreEqual(2, page.Chips.Count);
        Assert.AreEqual("집중", page.Chips[1].Text);
        Assert.AreEqual("m2", page.Chips[1].Params);
        Assert.AreEqual("FEmusic_home", page.Chips[1].BrowseId);

        Assert.AreEqual(2, page.Shelves.Count);
        var quick = page.Shelves[0];
        Assert.AreEqual("빠른 선곡", quick.Title);
        Assert.AreEqual(MusicShelfLayout.List, quick.Layout);
        Assert.AreEqual("RDAMPLquick", quick.PlayAll?.PlaylistId);
        Assert.AreEqual("Lumen Drive", quick.Items[0].Artist);
        Assert.AreEqual("UCa", quick.Items[0].ArtistBrowseId);
        Assert.AreEqual("https://i/120.jpg", quick.Items[0].ThumbnailUrl);

        var mixes = page.Shelves[1];
        Assert.AreEqual(MusicShelfLayout.Cards, mixes.Layout);
        Assert.AreEqual("FEmusic_mixed_for_you", mixes.MoreBrowseId);
        Assert.AreEqual(MusicItemKind.Playlist, mixes.Items[0].Kind);
        Assert.AreEqual("RDTMAK5uy_mix1", mixes.Items[0].PlaylistId);
        Assert.IsNull(page.Header);
    }

    [TestMethod]
    public void Search_reads_top_result_buttons_groups_and_filter_chips()
    {
        var root = J("""
            {"contents":{"tabbedSearchResultsRenderer":{"tabs":[{"tabRenderer":{"content":{"sectionListRenderer":{
              "header":{"chipCloudRenderer":{"chips":[
                {"chipCloudChipRenderer":{"text":{"runs":[{"text":"노래"}]},"navigationEndpoint":{"searchEndpoint":{"query":"mira","params":"songsP"}}}},
                {"chipCloudChipRenderer":{"text":{"runs":[{"text":"앨범"}]},"navigationEndpoint":{"searchEndpoint":{"query":"mira","params":"albumsP"}}}}
              ]}},
              "contents":[
                {"musicCardShelfRenderer":{
                  "header":{"musicCardShelfHeaderBasicRenderer":{"title":{"runs":[{"text":"상위 검색결과"}]}}},
                  "thumbnail":%THUMBS%,
                  "title":{"runs":[{"text":"Mira Sol","navigationEndpoint":{"browseEndpoint":{"browseId":"UCmira"}}}]},
                  "subtitle":{"runs":[{"text":"아티스트"},{"text":" • "},{"text":"구독자 12만명"}]},
                  "buttons":[
                    {"buttonRenderer":{"text":{"runs":[{"text":"셔플"}]},"icon":{"iconType":"MUSIC_SHUFFLE"},"command":{"watchPlaylistEndpoint":{"playlistId":"RDAOmira","params":"shuf"}}}},
                    {"buttonRenderer":{"text":{"runs":[{"text":"라디오"}]},"icon":{"iconType":"MIX"},"command":{"watchPlaylistEndpoint":{"playlistId":"RDEMmira"}}}}
                  ]}},
                {"musicShelfRenderer":{"title":{"runs":[{"text":"노래"}]},"contents":[%S1%]}}
              ]
            }}}}]}}}
            """,
            ("%S1%", SongRow("Paper Planes at Dawn", "s1",
                """{"text":"노래"},{"text":" • "},""" + Artist("Mira Sol", "UCmira") + """,{"text":" • "},{"text":"Dawn"},{"text":" • "},{"text":"3:18"}""")));

        var page = YtMusicParser.ParsePage(root);

        Assert.AreEqual("songsP", page.Chips[0].Params);
        Assert.IsNull(page.Chips[0].BrowseId);

        var top = page.Shelves[0].Items[0];
        Assert.AreEqual("Mira Sol", top.Title);
        Assert.AreEqual(MusicItemKind.Artist, top.Kind);
        Assert.AreEqual(2, top.Actions.Count);
        Assert.AreEqual("셔플", top.Actions[0].Text);
        Assert.AreEqual("shuf", top.Actions[0].Params);
        Assert.AreEqual("https://i/544.jpg", top.ThumbnailUrl);

        var songs = page.Shelves[1];
        Assert.AreEqual("노래", songs.Title);
        var song = songs.Items[0];
        Assert.AreEqual("Mira Sol", song.Artist);
        Assert.AreEqual("3:18", song.Duration);
        Assert.AreEqual("Mira Sol · Dawn · 3:18", song.Subtitle);
        Assert.AreEqual("s1", song.VideoId);
        Assert.AreEqual("PL1", song.PlaylistId);
    }

    [TestMethod]
    public void Playlist_page_reads_header_actions_and_tracks()
    {
        var root = J("""
            {"contents":{"twoColumnBrowseResultsRenderer":{
              "tabs":[{"tabRenderer":{"content":{"sectionListRenderer":{"contents":[{"musicResponsiveHeaderRenderer":{
                "thumbnail":%THUMBS%,
                "title":{"runs":[{"text":"드라이브"}]},
                "subtitle":{"runs":[{"text":"재생목록"},{"text":" • "},{"text":"2025"}]},
                "secondSubtitle":{"runs":[{"text":"48곡"},{"text":" • "},{"text":"2시간 51분"}]},
                "buttons":[
                  {"musicPlayButtonRenderer":{"playNavigationEndpoint":{"watchEndpoint":{"videoId":"t1","playlistId":"PLdrive"}}}},
                  {"menuRenderer":{"items":[
                    {"menuNavigationItemRenderer":{"text":{"runs":[{"text":"셔플 재생"}]},"icon":{"iconType":"MUSIC_SHUFFLE"},"navigationEndpoint":{"watchPlaylistEndpoint":{"playlistId":"PLdrive","params":"wAEB8gECKAE%3D"}}}},
                    {"menuNavigationItemRenderer":{"text":{"runs":[{"text":"라디오 시작"}]},"icon":{"iconType":"MIX"},"navigationEndpoint":{"watchPlaylistEndpoint":{"playlistId":"RDAMPLPLdrive"}}}}
                  ]}}
                ]}}]}}}}],
              "secondaryContents":{"sectionListRenderer":{"contents":[{"musicPlaylistShelfRenderer":{"contents":[%T1%,%T2%]}}]}}
            }}}
            """,
            ("%T1%", SongRow("Neon Harbor", "t1", Artist("Lumen Drive", "UCa") + """,{"text":", "},""" + Artist("Kite", "UCk"), "3:42")),
            ("%T2%", SongRow("Static Bloom", "t2", Artist("The Quiet Hours", "UCb"), "4:05")));

        var page = YtMusicParser.ParsePage(root);

        Assert.IsNotNull(page.Header);
        Assert.AreEqual("드라이브", page.Header.Title);
        Assert.AreEqual("48곡 • 2시간 51분", page.Header.SecondSubtitle);
        Assert.AreEqual("https://i/544.jpg", page.Header.ThumbnailUrl);
        Assert.AreEqual("PLdrive", page.Header.Play?.PlaylistId);
        Assert.AreEqual("wAEB8gECKAE%3D", page.Header.Shuffle?.Params);
        Assert.AreEqual("RDAMPLPLdrive", page.Header.Radio?.PlaylistId);

        Assert.AreEqual(1, page.Shelves.Count);
        var tracks = page.Shelves[0].Items;
        Assert.AreEqual(2, tracks.Count);
        Assert.AreEqual("Lumen Drive, Kite", tracks[0].Artist);
        Assert.AreEqual("3:42", tracks[0].Duration);
    }

    [TestMethod]
    public void Artist_page_header_gives_shuffle_and_radio()
    {
        var root = J("""
            {"header":{"musicImmersiveHeaderRenderer":{
              "title":{"runs":[{"text":"Mira Sol"}]},
              "thumbnail":%THUMBS%,
              "playButton":{"buttonRenderer":{"text":{"runs":[{"text":"셔플"}]},"navigationEndpoint":{"watchPlaylistEndpoint":{"playlistId":"RDAOx","params":"sh"}}}},
              "startRadioButton":{"buttonRenderer":{"text":{"runs":[{"text":"라디오"}]},"navigationEndpoint":{"watchPlaylistEndpoint":{"playlistId":"RDEMx"}}}}
            }}}
            """);

        var header = YtMusicParser.ParseHeader(root);

        Assert.AreEqual("RDEMx", header?.Radio?.PlaylistId);
        Assert.AreEqual("RDAOx", header?.Shuffle?.PlaylistId);
    }

    [TestMethod]
    public void Watch_next_finds_related_tab_and_artist()
    {
        var root = J("""
            {"contents":{"singleColumnMusicWatchNextResultsRenderer":{"tabbedRenderer":{"watchNextTabbedResultsRenderer":{"tabs":[
              {"tabRenderer":{"title":"다음 트랙","content":{"musicQueueRenderer":{"content":{"playlistPanelRenderer":{"contents":[
                {"playlistPanelVideoRenderer":{"title":{"runs":[{"text":"Golden Hour Static"}]},"videoId":"g1","selected":true,
                  "longBylineText":{"runs":[%A%,{"text":" • "},{"text":"Static"}]}}}
              ]}}}}}},
              {"tabRenderer":{"title":"가사","endpoint":{"browseEndpoint":{"browseId":"MPLYt_x"}}}},
              {"tabRenderer":{"title":"관련 항목","endpoint":{"browseEndpoint":{"browseId":"MPTRt_rel","browseEndpointContextSupportedConfigs":{"browseEndpointContextMusicConfig":{"pageType":"MUSIC_PAGE_TYPE_TRACK_RELATED"}}}}}}
            ]}}}}}
            """, ("%A%", Artist("Paper Moons", "UCpaper")));

        var (related, artist) = YtMusicParser.ParseWatchNext(root);

        Assert.AreEqual("MPTRt_rel", related);
        Assert.AreEqual("UCpaper", artist);
    }

    [TestMethod]
    public void Queue_reads_artist_duration_and_current()
    {
        var root = J("""
            {"items":[
              {"playlistPanelVideoRenderer":{"title":{"runs":[{"text":"A"}]},"videoId":"a","shortBylineText":{"runs":[{"text":"Lumen Drive"}]},"lengthText":{"runs":[{"text":"3:42"}]},
                "longBylineText":{"runs":[%A%]},"thumbnail":{"thumbnails":[{"url":"https://i/q.jpg","width":120}]}}},
              {"playlistPanelVideoWrapperRenderer":{"primaryRenderer":{"playlistPanelVideoRenderer":{"title":{"runs":[{"text":"B"}]},"videoId":"b","selected":true}}}}
            ],"autoPlaying":true}
            """, ("%A%", Artist("Lumen Drive", "UCa")));

        var queue = YtMusicParser.ParseQueue(root);

        Assert.AreEqual(2, queue.Count);
        Assert.AreEqual("Lumen Drive", queue[0].Artist);
        Assert.AreEqual("UCa", queue[0].ArtistBrowseId);
        Assert.AreEqual("3:42", queue[0].Duration);
        Assert.IsTrue(queue[1].IsCurrent);
        Assert.AreEqual(1, queue[1].QueueIndex);
    }

    [TestMethod]
    public void Moods_and_genres_buttons_become_openable_items()
    {
        var root = J("""
            {"contents":{"singleColumnBrowseResultsRenderer":{"tabs":[{"tabRenderer":{"content":{"sectionListRenderer":{"contents":[
              {"gridRenderer":{"header":{"gridHeaderRenderer":{"title":{"runs":[{"text":"분위기 및 상황"}]}}},"items":[
                {"musicNavigationButtonRenderer":{"buttonText":{"runs":[{"text":"집중"}]},"clickCommand":{"browseEndpoint":{"browseId":"FEmusic_moods_and_genres_category","params":"focusP"}}}}
              ]}}
            ]}}}}]}}}
            """);

        var page = YtMusicParser.ParsePage(root);

        var item = page.Shelves[0].Items[0];
        Assert.AreEqual("분위기 및 상황", page.Shelves[0].Title);
        Assert.AreEqual("집중", item.Title);
        Assert.AreEqual("focusP", item.BrowseParams);
        Assert.AreEqual(MusicItemKind.Other, item.Kind);
    }

    [TestMethod]
    public void Home_continuation_token_and_next_part_are_read()
    {
        var first = J("""
            {"contents":{"singleColumnBrowseResultsRenderer":{"tabs":[{"tabRenderer":{"content":{"sectionListRenderer":{
              "contents":[],
              "continuations":[{"nextContinuationData":{"continuation":"TOKEN1","clickTrackingParams":"x"}}]
            }}}}]}}}
            """);
        Assert.AreEqual("TOKEN1", YtMusicParser.ParsePage(first).Continuation);

        var next = J("""
            {"continuationContents":{"sectionListContinuation":{
              "contents":[{"musicCarouselShelfRenderer":{"header":{"musicCarouselShelfBasicHeaderRenderer":{"title":{"runs":[{"text":"나를 위한 믹스"}]}}},"contents":[%C1%]}}],
              "continuations":[{"nextContinuationData":{"continuation":"TOKEN2"}}]
            }}}
            """, ("%C1%", Card("나를 위한 믹스 1", "VLRDTMAK5uy_m", "Mira Sol")));
        var page = YtMusicParser.ParsePage(next);
        Assert.AreEqual("TOKEN2", page.Continuation);
        Assert.AreEqual("나를 위한 믹스", page.Shelves[0].Title);
    }

    [TestMethod]
    public void Play_counts_are_not_taken_for_the_artist()
    {
        var root = J("""
            {"contents":{"tabbedSearchResultsRenderer":{"tabs":[{"tabRenderer":{"content":{"sectionListRenderer":{"contents":[
              {"musicShelfRenderer":{"contents":[%S1%]}}
            ]}}}}]}}}
            """, ("%S1%", SongRow("Revolution (Stripped)", "r1", """{"text":"287만회 재생"}""", "3:46")));
        var song = YtMusicParser.ParsePage(root).Shelves[0].Items[0];
        Assert.AreEqual("", song.Artist);
        Assert.AreEqual("3:46", song.Duration);
    }
}
