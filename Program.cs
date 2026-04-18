using GtaMapTelegramBot.Bot;
using GtaMapTelegramBot.Services;

namespace GtaMapTelegramBot;

internal static class Program
{
    private static async Task Main()
    {
        var token = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.WriteLine("Задай переменную окружения TELEGRAM_BOT_TOKEN.");
            return;
        }

        await using var dataService = new GtaWebMapDataService();
        await using var screenshotService = new GtaMapScreenshotService();
        var bot = new TelegramGtaMapBot(token, dataService, screenshotService);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            bot.Stop();
        };

        await bot.RunAsync();
    }
}
