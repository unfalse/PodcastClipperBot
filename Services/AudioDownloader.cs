using System.ComponentModel;
using System.Diagnostics;
using PodcastClipperBot.Interfaces;

namespace PodcastClipperBot.Services;

public class AudioDownloader : IAudioDownloader
{
    // Выпуски бывают по 200-300 МБ: дефолтных 100 секунд HttpClient.Timeout
    // на медленном канале может не хватить, поэтому ставим щедрый лимит на передачу файла.
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

    // На подключение и получение заголовков ждём ограниченно, чтобы при недоступном хостинге
    // не держать пользователя в ожидании. Лимиты разные: обычный хост отвечает напрямую за пару
    // секунд, а путь через прокси бывает долгим (у российских хостингов заголовки приходят
    // через полминуты) — для него даём запас.
    private static readonly TimeSpan DirectConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProxyConnectTimeout = TimeSpan.FromSeconds(60);

    // Некоторые хостинги недоступны из текущей сети, но отдают тот же файл с другого узла.
    // api.mave.digital (URL, который указан на странице) не проходит TLS-рукопожатие из
    // России, а тот же путь на cdn.mave.digital отдаёт тот же файл.
    private static readonly (string From, string To)[] Mirrors =
    {
        ("api.mave.digital", "cdn.mave.digital"),
    };

    // Запасная стратегия — curl_safari15_3 (TLS-отпечаток настоящего Safari):
    // часть хостингов не отвечает обычным клиентам на рукопожатии TLS, а этот проходит,
    // хотя и не с первой попытки, поэтому повторяем несколько раз.
    private const int ImpersonateDirectAttempts = 4;
    private const int ImpersonateProxyAttempts = 2;
    private const int ImpersonateConnectTimeoutSeconds = 10;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AudioDownloader> _logger;

    public AudioDownloader(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<AudioDownloader> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<string> DownloadAudioAsync(string audioUrl, string destinationPath)
    {
        var proxyUrl = _configuration["PodcastProxy"];

        var failures = new List<string>();
        foreach (var url in GetDownloadUrls(audioUrl))
        {
            try
            {
                return await TryDownloadAudioAsync(url, destinationPath, proxyUrl);
            }
            catch (Exception ex)
            {
                failures.Add(ex.Message);
            }
        }

        throw new Exception(
            $"Не удалось скачать аудио (URL: {audioUrl}). Причины:\n" +
            string.Join("\n", failures));
    }

    /// <summary>
    /// Полный набор попыток для одного URL: HttpClient (прямо, через прокси) и curl_safari15_3
    /// (прямо, через прокси). Выбрасывает исключение с перечислением причин, если ни одна
    /// попытка не сработала.
    /// </summary>
    private async Task<string> TryDownloadAudioAsync(string audioUrl, string destinationPath, string? proxyUrl)
    {
        // Попытка 1: напрямую. Российские аудиохостинги (например, mave.digital), как правило,
        // доступны только так — через зарубежный прокси они могут не открываться.
        // Клиент живёт до конца метода: ответ читается потоком, пока он не закрыт.
        using var directClient = OutgoingHttpClient.Create(_httpClientFactory, proxyUrl: null, DownloadTimeout);
        var (directResponse, directFailure) = await TryGetResponseAsync(directClient, audioUrl, DirectConnectTimeout);

        if (directResponse is not null)
        {
            await SaveResponseAsync(directResponse, destinationPath);
            return destinationPath;
        }

        string? proxyFailure = null;
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            // Попытка 2: через прокси. Нужна для хостингов, недоступных из сети сервера напрямую
            // (например, заблокированных провайдером).
            _logger.LogWarning(
                "Не удалось скачать аудио напрямую ({Failure}); пробуем через прокси",
                directFailure);

            using var proxyClient = OutgoingHttpClient.Create(_httpClientFactory, proxyUrl, DownloadTimeout);
            var (proxyResponse, failure) = await TryGetResponseAsync(proxyClient, audioUrl, ProxyConnectTimeout);
            proxyFailure = failure;

            if (proxyResponse is not null)
            {
                _logger.LogInformation("Аудио получено через прокси.");
                await SaveResponseAsync(proxyResponse, destinationPath);
                return destinationPath;
            }
        }

        // Попытка 3: curl_safari15_3 — клиент с TLS-отпечатком настоящего Safari.
        // Некоторые хостинги вообще не отвечают обычным TLS-клиентам (.NET и curl): соединение
        // устанавливается, но рукопожатие зависает до таймаута. Отпечаток Safari они пропускают.
        _logger.LogWarning(
            "Не удалось скачать аудио через HttpClient (напрямую: {DirectFailure}); пробуем curl_safari15_3",
            directFailure);

        var (impersonateOk, impersonateFailure) =
            await TryDownloadViaImpersonateAsync(audioUrl, destinationPath, proxyUrl: null, ImpersonateDirectAttempts);
        if (impersonateOk)
            return destinationPath;

        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            var (impersonateProxyOk, impersonateProxyFailure) =
                await TryDownloadViaImpersonateAsync(audioUrl, destinationPath, proxyUrl, ImpersonateProxyAttempts);
            if (impersonateProxyOk)
                return destinationPath;

            impersonateFailure = $"{impersonateFailure}; через прокси: {impersonateProxyFailure}";
        }

        throw new Exception(
            $"Не удалось скачать аудио (напрямую: {directFailure}" +
            (proxyFailure is null ? string.Empty : $"; через прокси: {proxyFailure}") +
            $"; curl_safari15_3: {impersonateFailure}).");
    }

    /// <summary>
    /// URL к скачиванию: сначала зеркала, затем оригинальный. Зеркала перечисляем первыми,
    /// чтобы не тратить время на URL, который в текущей сети окажется недоступным
    /// (например, api.mave.digital блокирует TLS, а тот же путь на cdn.mave.digital
    /// отдаёт файл).
    /// </summary>
    private static IEnumerable<string> GetDownloadUrls(string audioUrl)
    {
        foreach (var (from, to) in Mirrors)
        {
            if (audioUrl.Contains($"{from}/", StringComparison.OrdinalIgnoreCase))
            {
                yield return audioUrl.Replace($"{from}/", $"{to}/", StringComparison.OrdinalIgnoreCase);
            }
        }

        yield return audioUrl;
    }

    /// <summary>
    /// Скачивает файл внешним curl_safari15_3 (TLS-отпечаток Safari) с повторами:
    /// такие хостинги отвечают не на каждую попытку. Возвращает true при успехе,
    /// иначе — текст последней причины неудачи. Если бинарника нет (например, локальный
    /// запуск на Windows), стратегия просто недоступна.
    /// </summary>
    private async Task<(bool Ok, string Failure)> TryDownloadViaImpersonateAsync(
        string audioUrl, string destinationPath, string? proxyUrl, int attempts)
    {
        var failure = "не удалось выполнить ни одной попытки";

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            // Убираем частично скачанный файл прошлой попытки.
            if (File.Exists(destinationPath))
                File.Delete(destinationPath);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "curl_safari15_3",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add("-sS");
                psi.ArgumentList.Add("-L");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("--connect-timeout");
                psi.ArgumentList.Add(ImpersonateConnectTimeoutSeconds.ToString());
                psi.ArgumentList.Add("--max-time");
                psi.ArgumentList.Add(((int)DownloadTimeout.TotalSeconds).ToString());
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add(destinationPath);
                if (!string.IsNullOrWhiteSpace(proxyUrl))
                {
                    psi.ArgumentList.Add("--proxy");
                    psi.ArgumentList.Add(proxyUrl);
                }
                psi.ArgumentList.Add(audioUrl);

                using var process = Process.Start(psi)
                    ?? throw new InvalidOperationException("Не удалось запустить curl_safari15_3.");

                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                using var timeoutCts = new CancellationTokenSource(DownloadTimeout + TimeSpan.FromMinutes(1));
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    process.Kill();
                    failure = "превышено общее время скачивания";
                    continue;
                }

                var stderr = (await stderrTask).Trim();
                await stdoutTask;

                var downloaded = new FileInfo(destinationPath);
                if (process.ExitCode == 0 && downloaded.Exists && downloaded.Length > 0)
                {
                    _logger.LogInformation(
                        "Аудио получено через curl_safari15_3 с попытки {Attempt} из {Attempts}.",
                        attempt, attempts);
                    return (true, string.Empty);
                }

                failure = string.IsNullOrWhiteSpace(stderr)
                    ? $"curl завершился с кодом {process.ExitCode}"
                    : stderr.Split('\n')[0].Trim();
                _logger.LogWarning(
                    "curl_safari15_3: попытка {Attempt} из {Attempts} не удалась: {Failure}",
                    attempt, attempts, failure);
            }
            catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
            {
                _logger.LogWarning("curl_safari15_3 недоступен: {Message}", ex.Message);
                return (false, "curl_safari15_3 не установлен");
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                _logger.LogWarning(
                    "curl_safari15_3: попытка {Attempt} из {Attempts} не удалась: {Failure}",
                    attempt, attempts, failure);
            }
        }

        if (File.Exists(destinationPath))
            File.Delete(destinationPath);

        return (false, failure);
    }

    /// <summary>
    /// Отправляет запрос и ждёт заголовки не дольше connectTimeout.
    /// Возвращает ответ при успехе либо текст причины неудачи.
    /// </summary>
    private static async Task<(HttpResponseMessage? Response, string? Failure)> TryGetResponseAsync(
        HttpClient client, string audioUrl, TimeSpan connectTimeout)
    {
        var connectCts = new CancellationTokenSource(connectTimeout);

        try
        {
            // СЕКРЕТНОЕ ОРУЖИЕ ДЛЯ СОБЕСЕДОВАНИЯ: HttpCompletionOption.ResponseHeadersRead
            // Мы говорим HttpClient не пытаться загрузить весь 100-мегабайтный файл в оперативную память (RAM) сразу,
            // а вернуть управление, как только будут прочитаны заголовки ответа.
            var response = await client.GetAsync(audioUrl, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);

            // Заголовки получены — таймаут подключения больше не нужен. Останавливаем таймер,
            // но не освобождаем источник: его токен ещё используется при чтении тела ответа.
            connectCts.CancelAfter(Timeout.InfiniteTimeSpan);

            if (response.IsSuccessStatusCode)
                return (response, null);

            var failure = $"HTTP {(int)response.StatusCode} ({response.StatusCode})";
            response.Dispose();
            connectCts.Dispose();
            return (null, failure);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            connectCts.Dispose();
            return (null, ex is TaskCanceledException ? "превышено время ожидания подключения" : ex.Message);
        }
    }

    private static async Task SaveResponseAsync(HttpResponseMessage response, string destinationPath)
    {
        using (response)
        {
            // Получаем сетевой поток (откуда читаем)
            using var streamToReadFrom = await response.Content.ReadAsStreamAsync();

            // Создаем файловый поток (куда пишем на жесткий диск)
            // Указываем размер буфера (8192 байта) и флаг useAsync: true для неблокирующей записи
            using var streamToWriteTo = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

            // Асинхронно переливаем данные из сети на диск небольшими порциями (буферами)
            await streamToReadFrom.CopyToAsync(streamToWriteTo);
        }
    }
}
