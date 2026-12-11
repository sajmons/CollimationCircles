using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CollimationCircles.Controls;
using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public sealed class CatalogDropdownTests
{
    private static List<TelescopeCatalogEntry> Telescopes() =>
    [
        new() { Brand = "Sky-Watcher", Model = "Explorer 200P", ApertureMm = 200, FocalLengthMm = 1000 },
        new() { Brand = "Sky-Watcher", Model = "Explorer 150P", ApertureMm = 150, FocalLengthMm = 750 },
        new() { Brand = "Celestron", Model = "C8", ApertureMm = 203, FocalLengthMm = 2032 },
    ];

    private static int VisibleItems(AutoCompleteBox box) =>
        ((Visual)box.GetVisualDescendants().OfType<Popup>().Single().Child!)
            .GetSelfAndVisualDescendants().OfType<ListBox>().Single().ItemCount;

    // Typing goes through the inner text box, which is what triggers the suggestion list.
    private static void Type(AutoCompleteBox box, string text)
    {
        box.GetVisualDescendants().OfType<TextBox>().Single().Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public async Task TelescopeBox_FiltersByTypedWordsAndOpensWithAllEntriesFromTheDropdownButton()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            settings.TelescopeCatalog.Clear();

            var window = new Window { Width = 400, Height = 600, Content = new OpticsUserControl() };
            window.Show();

            try
            {
                // The catalogs arrive after the window exists, as they do at application startup.
                settings.TelescopeCatalog.AddRange(Telescopes());
                Dispatcher.UIThread.RunJobs();

                var box = window.GetVisualDescendants().OfType<AutoCompleteBox>().First(b => b.Name == "TelescopeBox");
                var toggle = window.GetVisualDescendants().OfType<ToggleButton>().First();

                toggle.IsChecked = true;
                Dispatcher.UIThread.RunJobs();

                Assert.True(box.IsDropDownOpen);
                Assert.Equal(3, VisibleItems(box));

                toggle.IsChecked = false;
                Type(box, "explorer 150");
                Dispatcher.UIThread.RunJobs();

                Assert.True(box.IsDropDownOpen);
                Assert.Equal(1, VisibleItems(box));

                Type(box, "200p sky");
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, VisibleItems(box));

                box.SelectedItem = settings.TelescopeCatalog[0];
                Dispatcher.UIThread.RunJobs();
                toggle.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                toggle.IsChecked = true;
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(200, settings.TelescopeApertureMm);
                var fields = window.GetVisualDescendants().OfType<NumericUpDown>().ToList();
                Assert.Equal(200, fields[0].Value);
                Assert.Equal(1000, fields[1].Value);
                Assert.True(box.IsDropDownOpen);
                Assert.Equal(3, VisibleItems(box));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
