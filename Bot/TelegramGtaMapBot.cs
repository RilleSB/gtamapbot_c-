using System.Text;
using GtaMapTelegramBot.Models;
using GtaMapTelegramBot.Services;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace GtaMapTelegramBot.Bot;

public sealed class TelegramGtaMapBot
{
    private const int GroupsPageSize = 8;
    private const int PointsPageSize = 10;
    private const int MaxTelegramMessageLength = 3800;
    private static readonly string[] WarmupPriorityGroups = ["featured", "daily-collectibles"];

    private readonly TelegramBotClient _client;
    private readonly IGtaMapDataService _dataService;
    private readonly IGtaMapScreenshotService _screenshotService;
    private readonly ReceiverOptions _receiverOptions = new()
    {
        AllowedUpdates = []
    };

    private readonly CancellationTokenSource _cts = new();

    public TelegramGtaMapBot(
        string token,
        IGtaMapDataService dataService,
        IGtaMapScreenshotService screenshotService)
    {
        _client = new TelegramBotClient(token);
        _dataService = dataService;
        _screenshotService = screenshotService;
    }

    public async Task RunAsync()
    {
        var me = await _client.GetMe(_cts.Token);
        Console.WriteLine($"Бот запущен: @{me.Username}");

        _client.StartReceiving(
            updateHandler: HandleUpdateAsync,
            errorHandler: HandleErrorAsync,
            receiverOptions: _receiverOptions,
            cancellationToken: _cts.Token);

        _ = Task.Run(WarmupGroupsCacheAsync);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Бот остановлен.");
        }
    }

    public void Stop() => _cts.Cancel();

    private async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken cancellationToken)
    {
        if (update.Message?.Text is string text)
        {
            await HandleMessageAsync(update.Message, text, cancellationToken);
            return;
        }

        if (update.CallbackQuery is { } callbackQuery)
        {
            await HandleCallbackAsync(callbackQuery, cancellationToken);
        }
    }

    private async Task HandleMessageAsync(Message message, string text, CancellationToken cancellationToken)
    {
        var normalized = text.Trim().ToLowerInvariant();

        switch (normalized)
        {
            case "/start":
            case "/groups":
                await ShowGroupsAsync(message.Chat.Id, 0, null, false, cancellationToken);
                break;

            case "/list":
                await SendGroupsListAsync(message.Chat.Id, false, cancellationToken);
                break;

            case "/refresh":
                await ShowGroupsAsync(message.Chat.Id, 0, null, true, cancellationToken);
                break;

            default:
                await _client.SendMessage(
                    chatId: message.Chat.Id,
                    text: "Команды: /start, /groups, /list, /refresh",
                    cancellationToken: cancellationToken);
                break;
        }
    }

    private async Task HandleCallbackAsync(CallbackQuery callbackQuery, CancellationToken cancellationToken)
    {
        var data = callbackQuery.Data ?? string.Empty;
        var message = callbackQuery.Message;
        if (message is null)
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, "Сообщение недоступно, открой /start заново.", cancellationToken);
            return;
        }

        var chatId = message.Chat.Id;
        var messageId = message.MessageId;

        if (data == "noop")
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, null, cancellationToken);
            return;
        }

        if (data == "refresh")
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, "Обновляю...", cancellationToken);
            RunInBackground(chatId, async () =>
            {
                await ShowGroupsAsync(
                    chatId,
                    0,
                    messageId,
                    true,
                    _cts.Token);
            });
            return;
        }

        if (data == "groups_list")
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, "Формирую список групп...", cancellationToken);
            RunInBackground(chatId, async () =>
            {
                await SendGroupsListAsync(chatId, false, _cts.Token);
            });
            return;
        }

        if (data.StartsWith("page:", StringComparison.Ordinal))
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, null, cancellationToken);
            if (int.TryParse(data[5..], out var groupsPage))
            {
                RunInBackground(chatId, async () =>
                {
                    await ShowGroupsAsync(
                        chatId,
                        groupsPage,
                        messageId,
                        false,
                        _cts.Token);
                });
            }

            return;
        }

        if (data.StartsWith("group:", StringComparison.Ordinal))
        {
            var group = data[6..];
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, "Загружаю подкатегории...", cancellationToken);
            RunInBackground(chatId, async () =>
            {
                await SendSubcategoriesAsync(chatId, group, _cts.Token);
            });
            return;
        }

        if (TryParseGroupAndSlug(data, "sub", out var subGroup, out var subSlug))
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, "Загружаю точки...", cancellationToken);
            RunInBackground(chatId, async () =>
            {
                await SendSubcategoryPointsAsync(chatId, subGroup, subSlug, 0, _cts.Token);
            });
            return;
        }

        if (TryParseGroupSlugAndPage(data, "ptpg", out var pageGroup, out var pageSlug, out var page))
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, null, cancellationToken);
            RunInBackground(chatId, async () =>
            {
                await SendSubcategoryPointsAsync(chatId, pageGroup, pageSlug, page, _cts.Token);
            });
            return;
        }

        if (TryParseGroupSlugAndIndex(data, "pt", out var pointGroup, out var pointSlug, out var pointIndex))
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, "Готовлю скрин...", cancellationToken);
            RunInBackground(chatId, async () =>
            {
                await _client.SendMessage(chatId, "Начал генерацию скрина вблизи, это может занять до 1-2 минут.", cancellationToken: _cts.Token);
                await SendPointScreenshotsAsync(chatId, pointGroup, pointSlug, pointIndex, _cts.Token);
            });
            return;
        }

        if (TryParseGroupSlugAndIndex(data, "shot", out var shotGroup, out var shotSlug, out var shotIndex))
        {
            await TryAnswerCallbackQueryAsync(callbackQuery.Id, "Готовлю скрин...", cancellationToken);
            RunInBackground(chatId, async () =>
            {
                await _client.SendMessage(chatId, "Начал генерацию скрина вблизи, это может занять до 1-2 минут.", cancellationToken: _cts.Token);
                await SendPointScreenshotsAsync(chatId, shotGroup, shotSlug, shotIndex, _cts.Token);
            });
            return;
        }

        await TryAnswerCallbackQueryAsync(callbackQuery.Id, null, cancellationToken);
    }

    private void RunInBackground(ChatId chatId, Func<Task> operation)
    {
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await operation();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Background callback task failed: {ex.Message}");
                    try
                    {
                        await _client.SendMessage(
                            chatId: chatId,
                            text: $"Ошибка обработки запроса: {ex.Message}",
                            cancellationToken: _cts.Token);
                    }
                    catch
                    {
                    }
                }
            });
    }

    private async Task TryAnswerCallbackQueryAsync(
        string callbackQueryId,
        string? text,
        CancellationToken cancellationToken)
    {
        try
        {
            await _client.AnswerCallbackQuery(callbackQueryId, text: text, cancellationToken: cancellationToken);
        }
        catch (ApiRequestException ex) when (IsCallbackQueryExpired(ex))
        {
            Console.WriteLine($"Callback query expired/invalid: {ex.Message}");
        }
    }

    private static bool IsCallbackQueryExpired(ApiRequestException ex)
    {
        if (ex.ErrorCode != 400)
        {
            return false;
        }

        var message = ex.Message.ToLowerInvariant();
        return message.Contains("query is too old", StringComparison.Ordinal) ||
               message.Contains("query id is invalid", StringComparison.Ordinal);
    }

    private async Task ShowGroupsAsync(
        ChatId chatId,
        int page,
        int? messageId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        int? responseMessageId = messageId;
        try
        {
            if (responseMessageId is null)
            {
                var loadingMessage = await _client.SendMessage(
                    chatId: chatId,
                    text: "Загружаю категории...",
                    cancellationToken: cancellationToken);

                responseMessageId = loadingMessage.MessageId;
            }

            await _client.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cancellationToken);
            var snapshot = await _dataService.GetGroupsAsync(forceRefresh, cancellationToken);

            if (snapshot.Groups.Count == 0)
            {
                const string noDataText = "Не получилось получить группы с карты.";
                if (responseMessageId is int existingMessageId)
                {
                    await _client.EditMessageText(chatId, existingMessageId, noDataText, cancellationToken: cancellationToken);
                }
                else
                {
                    await _client.SendMessage(chatId, noDataText, cancellationToken: cancellationToken);
                }

                return;
            }

            var totalPages = (int)Math.Ceiling(snapshot.Groups.Count / (double)GroupsPageSize);
            totalPages = Math.Max(totalPages, 1);
            page = Math.Clamp(page, 0, totalPages - 1);

            var text =
                "Выбери категорию с карты GTA Online.\n" +
                "Данные на карте меняются каждый день, поэтому бот обновляет их автоматически.\n\n" +
                $"Обновлено на GTALens: {snapshot.SourceTimestampUtc}\n" +
                $"Обновлено в боте: {snapshot.FetchedAtUtc:yyyy-MM-dd HH:mm:ss} UTC";

            var keyboard = BuildGroupsKeyboard(snapshot.Groups, page, totalPages);

            if (responseMessageId is int editMessageId)
            {
                await _client.EditMessageText(
                    chatId: chatId,
                    messageId: editMessageId,
                    text: text,
                    replyMarkup: keyboard,
                    cancellationToken: cancellationToken);
            }
            else
            {
                await _client.SendMessage(
                    chatId: chatId,
                    text: text,
                    replyMarkup: keyboard,
                    cancellationToken: cancellationToken);
            }
        }
        catch (Exception ex)
        {
            if (responseMessageId is int editMessageId)
            {
                await _client.EditMessageText(
                    chatId: chatId,
                    messageId: editMessageId,
                    text: $"Ошибка загрузки данных: {ex.Message}",
                    cancellationToken: cancellationToken);
            }
            else
            {
                await _client.SendMessage(
                    chatId: chatId,
                    text: $"Ошибка загрузки данных: {ex.Message}",
                    cancellationToken: cancellationToken);
            }
        }
    }

    private async Task WarmupGroupsCacheAsync()
    {
        try
        {
            var snapshot = await _dataService.GetGroupsAsync(false, _cts.Token);
            if (snapshot.Groups.Count == 0)
            {
                return;
            }

            var availableGroups = snapshot.Groups
                .Select(group => group.Group)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var group in WarmupPriorityGroups)
            {
                if (!availableGroups.Contains(group))
                {
                    continue;
                }

                try
                {
                    _ = await _dataService.GetGroupDetailsAsync(group, false, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Не удалось прогреть группу '{group}': {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Не удалось прогреть кэш групп: {ex.Message}");
        }
    }

    private async Task SendSubcategoriesAsync(ChatId chatId, string group, CancellationToken cancellationToken)
    {
        try
        {
            await _client.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cancellationToken);
            var details = await _dataService.GetGroupDetailsAsync(group, false, cancellationToken);

            if (details is null)
            {
                await _client.SendMessage(chatId, "Группа не найдена.", cancellationToken: cancellationToken);
                return;
            }

            var subcategories = details.Subcategories
                .Where(sub => sub.Points.Count > 0)
                .ToList();

            if (subcategories.Count == 0)
            {
                await _client.SendMessage(
                    chatId,
                    $"{details.Title}\nВ этой группе не найдено точек с координатами.",
                    cancellationToken: cancellationToken);
                return;
            }

            var text =
                $"{details.Title}\n" +
                $"Подкатегорий с точками: {subcategories.Count}\n" +
                $"Обновлено на GTALens: {details.SourceTimestampUtc}\n\n" +
                "Выбери подкатегорию:";

            await _client.SendMessage(
                chatId,
                text,
                replyMarkup: BuildSubcategoriesKeyboard(details.Group, subcategories),
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            await _client.SendMessage(
                chatId: chatId,
                text: $"Ошибка получения группы {group}: {ex.Message}",
                cancellationToken: cancellationToken);
        }
    }

    private async Task SendSubcategoryPointsAsync(
        ChatId chatId,
        string group,
        string subcategorySlug,
        int page,
        CancellationToken cancellationToken)
    {
        try
        {
            await _client.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cancellationToken);
            var details = await _dataService.GetGroupDetailsAsync(group, false, cancellationToken);

            if (details is null)
            {
                await _client.SendMessage(chatId, "Группа не найдена.", cancellationToken: cancellationToken);
                return;
            }

            var subcategory = details.Subcategories.FirstOrDefault(
                sub => string.Equals(sub.Slug, subcategorySlug, StringComparison.OrdinalIgnoreCase));

            if (subcategory is null)
            {
                await _client.SendMessage(chatId, "Подкатегория не найдена.", cancellationToken: cancellationToken);
                return;
            }

            if (subcategory.Points.Count == 0)
            {
                await _client.SendMessage(chatId, "В этой подкатегории нет точек.", cancellationToken: cancellationToken);
                return;
            }

            var totalPages = (int)Math.Ceiling(subcategory.Points.Count / (double)PointsPageSize);
            totalPages = Math.Max(totalPages, 1);
            page = Math.Clamp(page, 0, totalPages - 1);

            var startIndex = page * PointsPageSize;
            var pointsOnPage = subcategory.Points
                .Skip(startIndex)
                .Take(PointsPageSize)
                .ToList();

            var lines = new StringBuilder();
            lines.AppendLine(details.Title);
            lines.AppendLine($"Подкатегория: {subcategory.Title}");
            lines.AppendLine($"Точек: {subcategory.Points.Count}");
            lines.AppendLine($"Страница: {page + 1}/{totalPages}");
            lines.AppendLine();
            lines.AppendLine("Выбери точку (скрин вблизи отправится сразу):");

            for (var i = 0; i < pointsOnPage.Count; i++)
            {
                var absoluteIndex = startIndex + i;
                lines.AppendLine($"{absoluteIndex + 1}. {pointsOnPage[i].Name}");
            }

            await _client.SendMessage(
                chatId,
                lines.ToString(),
                replyMarkup: BuildPointsKeyboard(details.Group, subcategory.Slug, subcategory.Points, page, totalPages),
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            await _client.SendMessage(
                chatId: chatId,
                text: $"Ошибка получения подкатегории {subcategorySlug}: {ex.Message}",
                cancellationToken: cancellationToken);
        }
    }

    private async Task SendPointDetailsAsync(
        ChatId chatId,
        string group,
        string subcategorySlug,
        int pointIndex,
        CancellationToken cancellationToken)
    {
        try
        {
            await _client.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cancellationToken);
            var details = await _dataService.GetGroupDetailsAsync(group, false, cancellationToken);

            if (details is null)
            {
                await _client.SendMessage(chatId, "Группа не найдена.", cancellationToken: cancellationToken);
                return;
            }

            var subcategory = details.Subcategories.FirstOrDefault(
                sub => string.Equals(sub.Slug, subcategorySlug, StringComparison.OrdinalIgnoreCase));

            if (subcategory is null)
            {
                await _client.SendMessage(chatId, "Подкатегория не найдена.", cancellationToken: cancellationToken);
                return;
            }

            if (pointIndex < 0 || pointIndex >= subcategory.Points.Count)
            {
                await _client.SendMessage(chatId, "Точка вне диапазона.", cancellationToken: cancellationToken);
                return;
            }

            var point = subcategory.Points[pointIndex];
            var pointsPage = pointIndex / PointsPageSize;

            var text =
                $"{details.Title}\n" +
                $"Подкатегория: {subcategory.Title}\n" +
                $"Точка: {point.Name}\n\n" +
                $"Координаты:\nLng: {point.X:0.###}\nLat: {point.Y:0.###}";

            await _client.SendMessage(
                chatId,
                text,
                replyMarkup: BuildPointActionsKeyboard(group, subcategorySlug, pointIndex, pointsPage),
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            await _client.SendMessage(
                chatId: chatId,
                text: $"Ошибка получения точки: {ex.Message}",
                cancellationToken: cancellationToken);
        }
    }

    private async Task SendGroupsListAsync(ChatId chatId, bool forceRefresh, CancellationToken cancellationToken)
    {
        try
        {
            await _client.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cancellationToken);
            var snapshot = await _dataService.GetGroupsAsync(forceRefresh, cancellationToken);
            if (snapshot.Groups.Count == 0)
            {
                await _client.SendMessage(chatId, "Не получилось получить список групп.", cancellationToken: cancellationToken);
                return;
            }

            var messages = BuildGroupsListMessages(snapshot.Groups, snapshot.SourceTimestampUtc, snapshot.FetchedAtUtc);
            foreach (var messageText in messages)
            {
                await _client.SendMessage(chatId, messageText, cancellationToken: cancellationToken);
            }
        }
        catch (Exception ex)
        {
            await _client.SendMessage(
                chatId: chatId,
                text: $"Ошибка получения списка групп: {ex.Message}",
                cancellationToken: cancellationToken);
        }
    }

    private async Task SendPointScreenshotsAsync(
        ChatId chatId,
        string group,
        string subcategorySlug,
        int pointIndex,
        CancellationToken cancellationToken)
    {
        try
        {
            var details = await _dataService.GetGroupDetailsAsync(group, false, cancellationToken);
            if (details is null)
            {
                await _client.SendMessage(chatId, "Группа не найдена.", cancellationToken: cancellationToken);
                return;
            }

            var subcategory = details.Subcategories.FirstOrDefault(
                sub => string.Equals(sub.Slug, subcategorySlug, StringComparison.OrdinalIgnoreCase));

            if (subcategory is null)
            {
                await _client.SendMessage(chatId, "Подкатегория не найдена.", cancellationToken: cancellationToken);
                return;
            }

            if (pointIndex < 0 || pointIndex >= subcategory.Points.Count)
            {
                await _client.SendMessage(chatId, "Точка вне диапазона.", cancellationToken: cancellationToken);
                return;
            }

            var point = subcategory.Points[pointIndex];
            await _client.SendChatAction(chatId, ChatAction.UploadPhoto, cancellationToken: cancellationToken);
            var screenshots = await _screenshotService.BuildPointScreenshotsAsync(new GtaPoint(point.X, point.Y), cancellationToken);

            await using (var nearStream = new MemoryStream(screenshots.ZoomIn))
            {
                await _client.SendPhoto(
                    chatId: chatId,
                    photo: InputFile.FromStream(nearStream, $"zoom_in_{group}_{pointIndex + 1}.jpg"),
                    caption: $"{details.Title}\n{subcategory.Title}\n{point.Name}\nLng: {point.X:0.###}, Lat: {point.Y:0.###}\nВид: вблизи",
                    cancellationToken: cancellationToken);
            }
        }
        catch (Exception ex)
        {
            await _client.SendMessage(
                chatId: chatId,
                text: $"Ошибка генерации скриншотов: {ex.Message}",
                cancellationToken: cancellationToken);
        }
    }

    private static IReadOnlyList<string> BuildGroupsListMessages(
        IReadOnlyList<GtaGroupSummary> groups,
        string sourceTimestampUtc,
        DateTimeOffset fetchedAtUtc)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        sb.AppendLine("Список групп GTA Online:");
        sb.AppendLine($"Всего групп: {groups.Count}");
        sb.AppendLine($"Обновлено на GTALens: {sourceTimestampUtc}");
        sb.AppendLine($"Обновлено в боте: {fetchedAtUtc:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine();

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var line = $"{i + 1}. {group.Title} ({group.PointCount})";

            if (sb.Length + line.Length + 1 > MaxTelegramMessageLength)
            {
                result.Add(sb.ToString().TrimEnd());
                sb.Clear();
                sb.AppendLine("Список групп (продолжение):");
                sb.AppendLine();
            }

            sb.AppendLine(line);
        }

        if (sb.Length > 0)
        {
            result.Add(sb.ToString().TrimEnd());
        }

        return result;
    }

    private static InlineKeyboardMarkup BuildGroupsKeyboard(IReadOnlyList<GtaGroupSummary> groups, int page, int totalPages)
    {
        var rows = new List<List<InlineKeyboardButton>>();

        var pageGroups = groups
            .Skip(page * GroupsPageSize)
            .Take(GroupsPageSize)
            .ToList();

        foreach (var group in pageGroups)
        {
            rows.Add(
            [
                InlineKeyboardButton.WithCallbackData(
                    text: $"{group.Title} ({group.PointCount})",
                    callbackData: $"group:{group.Group}")
            ]);
        }

        var navRow = new List<InlineKeyboardButton>();
        if (page > 0)
        {
            navRow.Add(InlineKeyboardButton.WithCallbackData("Назад", $"page:{page - 1}"));
        }

        navRow.Add(InlineKeyboardButton.WithCallbackData($"{page + 1}/{totalPages}", "noop"));

        if (page < totalPages - 1)
        {
            navRow.Add(InlineKeyboardButton.WithCallbackData("Вперед", $"page:{page + 1}"));
        }

        rows.Add(navRow);
        rows.Add(
        [
            InlineKeyboardButton.WithCallbackData("Обновить данные", "refresh"),
            InlineKeyboardButton.WithCallbackData("Список групп", "groups_list")
        ]);

        return new InlineKeyboardMarkup(rows);
    }

    private static InlineKeyboardMarkup BuildSubcategoriesKeyboard(
        string group,
        IReadOnlyList<GtaSubcategoryDetails> subcategories)
    {
        var rows = new List<List<InlineKeyboardButton>>();

        foreach (var subcategory in subcategories)
        {
            rows.Add(
            [
                InlineKeyboardButton.WithCallbackData(
                    text: $"{subcategory.Title} ({subcategory.Points.Count})",
                    callbackData: $"sub:{group}:{subcategory.Slug}")
            ]);
        }

        rows.Add([InlineKeyboardButton.WithCallbackData("К группам", "page:0")]);
        return new InlineKeyboardMarkup(rows);
    }

    private static InlineKeyboardMarkup BuildPointsKeyboard(
        string group,
        string subcategorySlug,
        IReadOnlyList<GtaNamedPoint> points,
        int page,
        int totalPages)
    {
        var rows = new List<List<InlineKeyboardButton>>();

        var start = page * PointsPageSize;
        var finishExclusive = Math.Min(start + PointsPageSize, points.Count);

        for (var i = start; i < finishExclusive; i++)
        {
            rows.Add(
            [
                InlineKeyboardButton.WithCallbackData(
                    text: $"{i + 1}. {Truncate(points[i].Name, 48)}",
                    callbackData: $"pt:{group}:{subcategorySlug}:{i}")
            ]);
        }

        if (totalPages > 1)
        {
            var navRow = new List<InlineKeyboardButton>();
            if (page > 0)
            {
                navRow.Add(InlineKeyboardButton.WithCallbackData("Назад", $"ptpg:{group}:{subcategorySlug}:{page - 1}"));
            }

            navRow.Add(InlineKeyboardButton.WithCallbackData($"{page + 1}/{totalPages}", "noop"));

            if (page < totalPages - 1)
            {
                navRow.Add(InlineKeyboardButton.WithCallbackData("Вперед", $"ptpg:{group}:{subcategorySlug}:{page + 1}"));
            }

            rows.Add(navRow);
        }

        rows.Add([InlineKeyboardButton.WithCallbackData("К подкатегориям", $"group:{group}")]);

        return new InlineKeyboardMarkup(rows);
    }

    private static InlineKeyboardMarkup BuildPointActionsKeyboard(
        string group,
        string subcategorySlug,
        int pointIndex,
        int pointsPage)
    {
        return new InlineKeyboardMarkup(
        [
            [InlineKeyboardButton.WithCallbackData("Скрин (вблизи)", $"shot:{group}:{subcategorySlug}:{pointIndex}")],
            [InlineKeyboardButton.WithCallbackData("Назад к точкам", $"ptpg:{group}:{subcategorySlug}:{pointsPage}")],
            [InlineKeyboardButton.WithCallbackData("К подкатегориям", $"group:{group}")]
        ]);
    }

    private static bool TryParseGroupAndSlug(string payload, string prefix, out string group, out string slug)
    {
        group = string.Empty;
        slug = string.Empty;

        var parts = payload.Split(':', StringSplitOptions.None);
        if (parts.Length != 3 || !string.Equals(parts[0], prefix, StringComparison.Ordinal))
        {
            return false;
        }

        group = parts[1];
        slug = parts[2];
        return !string.IsNullOrWhiteSpace(group) && !string.IsNullOrWhiteSpace(slug);
    }

    private static bool TryParseGroupSlugAndIndex(
        string payload,
        string prefix,
        out string group,
        out string slug,
        out int index)
    {
        group = string.Empty;
        slug = string.Empty;
        index = -1;

        var parts = payload.Split(':', StringSplitOptions.None);
        if (parts.Length != 4 || !string.Equals(parts[0], prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[3], out index))
        {
            return false;
        }

        group = parts[1];
        slug = parts[2];
        return !string.IsNullOrWhiteSpace(group) && !string.IsNullOrWhiteSpace(slug);
    }

    private static bool TryParseGroupSlugAndPage(
        string payload,
        string prefix,
        out string group,
        out string slug,
        out int page)
    {
        page = -1;
        var ok = TryParseGroupSlugAndIndex(payload, prefix, out group, out slug, out var index);
        if (!ok)
        {
            return false;
        }

        page = index;
        return page >= 0;
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 3)
        {
            return text[..maxLength];
        }

        return text[..(maxLength - 3)] + "...";
    }

    private static Task HandleErrorAsync(ITelegramBotClient botClient, Exception exception, CancellationToken cancellationToken)
    {
        var error = exception switch
        {
            ApiRequestException apiRequestException =>
                $"Ошибка Telegram API:\n[{apiRequestException.ErrorCode}]\n{apiRequestException.Message}",
            _ => exception.ToString()
        };

        Console.WriteLine(error);
        return Task.CompletedTask;
    }
}
