using System.IO;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace EpubLiteReader.UiTests;

public sealed class ReadingSessionTests
{
    [UiFact]
    public void ArrowKeys_AdvanceOneChapterOrSpreadPerPress()
    {
        var book = new TestBook { Title = "Page turns " + Guid.NewGuid().ToString("N") };
        for (var chapter = 1; chapter <= 7; chapter++)
            book.Chapter($"chapter{chapter}.xhtml", $"<p>Chapter {chapter}.</p>");

        using var session = book.Open();
        session.WaitUntilReady();
        var ui = new UiDriver(session);
        var count = session.Invoke(w => UiKit.CountNavigations(w.WebLeft));
        void FocusBook() => ui.FocusDocument(requireDocument: true);

        void Turn(string key, int expectedSpine, Action focus)
        {
            focus();
            var (before, navigations) = session.Invoke(w => (w.CurrentSpine, count()));
            ui.SendKeys(key);
            ui.WaitUntil(s => s.NavIdle && s.Spine != before, $"page turn from spine {before}");
            session.Run(async w =>
            {
                await w.WhenNavIdleAsync();
                Assert.Equal(expectedSpine, w.CurrentSpine);
                Assert.Equal(navigations + 1, count());
            });
        }

        Turn("{RIGHT}", 1, FocusBook);
        Turn("{RIGHT}", 2, ui.FocusChrome);
        Turn("{LEFT}", 1, FocusBook);
        Turn("{PGDN}", 2, FocusBook);
        Turn("{PGUP}", 1, FocusBook);

        session.Run(async w =>
        {
            w.ModeFacing.IsChecked = true;
            await w.WhenNavIdleAsync();
        });
        Turn("{RIGHT}", 3, FocusBook);
        Turn("{LEFT}", 1, ui.FocusChrome);
    }

    [UiFact]
    public void SampleBook_CoversTheReadingWindow()
    {
        using var session = StaReadingSession.Open(StaReadingSession.SampleEpub);
        var ui = new UiDriver(session);

        ui.WaitUntil(s => !string.IsNullOrWhiteSpace(s.Book) && s.NavIdle && s.SpineCount == 2, "sample book", 60);

        ui.FocusDocument();
        ui.SendKeys("2");
        ui.WaitUntil(s => s.Mode == "Facing" && s.NavIdle, "facing mode");
        Assert.True(session.IsRightPaneVisible());

        ui.FocusDocument();
        ui.SendKeys("{RIGHT}");
        ui.WaitUntil(s => s.Mode == "Facing" && s.NavIdle && s.Spine >= 1, "facing next page");
        Assert.True(session.IsRightPaneVisible());

        ui.FocusDocument();
        ui.SendKeys("{F4}");
        ui.WaitUntil(s => s.ChapterPane, "chapter sidebar open");
        ui.SendKeys("{F4}");
        ui.WaitUntil(s => !s.ChapterPane, "chapter sidebar closed");

        ui.FocusDocument();
        ui.SendKeys("3");
        ui.WaitUntil(s => s.Mode == "Continuous" && s.NavIdle, "continuous mode");
        Assert.False(session.IsRightPaneVisible());

        ui.Invoke("Search");
        ui.SendKeys("rivers{ENTER}");
        ui.WaitUntil(s => !string.IsNullOrWhiteSpace(s.SearchStatus) && s.NavIdle, "search results");
        ui.SendKeys("{ESC}");
        WaitUntil(ui.IsSearchBoxOffscreen, "search closed");

        ui.Invoke("Increase text size (Ctrl++)");
        ui.WaitUntil(s => s.FontScale > 1.05, "larger text");
        ui.FocusChrome();
        ui.SendKeys("^0");
        ui.WaitUntil(s => Math.Abs(s.FontScale - 1) < 0.01, "text size restored");

        ui.Invoke("Theme");
        ui.WaitUntil(s => s.Theme != "Light", "theme changed");

        ui.FocusChrome();
        ui.SendKeys("b");
        ui.WaitUntil(s => s.BookmarkCount == 1, "bookmark added");

        ui.FocusDocument();
        ui.SendKeys("{F11}");
        ui.WaitUntil(s => s.Fullscreen, "fullscreen");
        ui.SendKeys("{ESC}");
        ui.WaitUntil(s => !s.Fullscreen, "left fullscreen");

        ui.InvokeAboutAndClose();
    }

    private static void WaitUntil(Func<bool> predicate, string what, int timeoutSec = 10)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutSec)
        {
            if (predicate())
                return;
            Thread.Sleep(100);
        }

        throw new TimeoutException("Timed out waiting for " + what + ".");
    }
}
