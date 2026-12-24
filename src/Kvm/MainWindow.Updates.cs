using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Ultax;

public partial class MainWindow
{
    private static readonly string InstalledVersion = typeof(MainWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    private readonly DispatcherTimer updateClock = new() { Interval = TimeSpan.FromHours(12) };
    private UpdateRelease? latest;
    private UpdatePackage? pendingUpdate;
    private CancellationTokenSource? updateJob;
    private string updateNote = "Проверка ещё не выполнялась.";
    private bool installingUpdate;
    private int? downloadPercent;
    private ProgressBar? updateBar;
    private TextBlock? progressText;

    internal void StartUpdates()
    {
        updateClock.Tick += (_, _) => CheckAutomatically();
        updateClock.Start();
        CheckAutomatically();
    }

    private void CheckAutomatically()
    {
        if (book.AutoUpdate && !unreadable && updateJob == null && pendingUpdate == null && !exiting)
            _ = FetchUpdate(true);
    }

    private void StopUpdates()
    {
        updateClock.Stop();
        updateJob?.Cancel();
        if (!installingUpdate) pendingUpdate?.Discard();
    }

    private void UpdatesClick(object sender, RoutedEventArgs e) => Switch(View.Updates);

    private void ShowUpdateState()
    {
        BuildLabel.Foreground = pendingUpdate == null ? (System.Windows.Media.Brush)FindResource("Muted") : Paint.B("#72DCB6");
        if (current == View.Updates && !exiting) Switch(View.Updates);
    }

    private void AutoUpdateClick()
    {
        if (unreadable || previewOnly || installingUpdate) return;
        book.AutoUpdate = !book.AutoUpdate;
        if (!Persist())
        {
            book.AutoUpdate = !book.AutoUpdate;
            updateNote = "Не удалось сохранить настройку. Проверьте доступ к файлу профилей.";
            ShowUpdateState();
            return;
        }
        if (book.AutoUpdate) CheckAutomatically();
        else CancelUpdate();
        ShowUpdateState();
    }

    private void CancelUpdate()
    {
        if (installingUpdate) return;
        updateJob?.Cancel();
        pendingUpdate?.Discard();
        pendingUpdate = null;
        updateNote = "Установка отменена. Текущая версия сохранена.";
        ShowUpdateState();
    }

    private static bool IsUpdateError(Exception e) => e is IOException or InvalidDataException or
        InvalidOperationException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or
        TimeoutException or JsonException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception
        or ArgumentException or NotSupportedException;

    private async Task FetchUpdate(bool download)
    {
        if (previewOnly || updateJob != null || installingUpdate || pendingUpdate != null || exiting) return;
        using var job = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        updateJob = job;
        updateNote = "Проверяем стабильную версию на GitHub…";
        ShowUpdateState();
        try
        {
            var release = await UpdateRelease.Check(job.Token);
            job.Token.ThrowIfCancellationRequested();
            latest = release;
            if (!release.NewerThan(InstalledVersion))
            {
                updateNote = $"Проверено {DateTime.Now:g}. Более новой стабильной версии нет.";
                return;
            }
            if (!download)
            {
                updateNote = $"Доступна новая версия · {release.Bytes / 1048576.0:F1} МиБ.";
                return;
            }
            updateNote = $"Загрузка версии {release.Version}. После загрузки программа проверит SHA-256.";
            downloadPercent = 0;
            ShowUpdateState();
            var progress = new Progress<int>(p =>
            {
                if (exiting || updateJob != job || job.IsCancellationRequested) return;
                downloadPercent = p;
                if (updateBar != null) updateBar.Value = p;
                if (progressText != null) progressText.Text = p == 100 ? "Проверка SHA-256…" : $"{p} %";
            });
            job.CancelAfter(TimeSpan.FromMinutes(10));
            var package = new UpdatePackage(release, AppContext.BaseDirectory);
            await Task.Run(() => package.Download(progress, job.Token), job.Token);
            if (job.IsCancellationRequested || exiting)
            {
                package.Discard();
                return;
            }
            pendingUpdate = package;
            updateNote = "Архив проверен. Установка пройдёт при полном выходе из ULTAX KVM.";
            tray?.Notify($"Версия {release.Version} готова к установке при выходе.");
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            updateNote = error switch
            {
                OperationCanceledException => "Проверка или загрузка прервана. Текущая версия сохранена.",
                HttpRequestException => "GitHub недоступен. Проверьте подключение и повторите попытку позже.",
                IOException or UnauthorizedAccessException => "Проверьте место на диске, права на запись и состав папки приложения.",
                _ => "Проверка выпуска или SHA-256 не пройдена. Установка отменена."
            };
        }
        finally
        {
            updateJob = null;
            downloadPercent = null;
            ShowUpdateState();
        }
    }

    private async Task InstallUpdate(bool restart)
    {
        if (previewOnly || installingUpdate || pendingUpdate is not { } package || exiting) return;
        if (restart && (connecting != null || link != null || Transferring))
        {
            updateNote = "Завершите сеанс перед перезапуском. Можно оставить установку до выхода.";
            ShowUpdateState();
            return;
        }
        installingUpdate = true;
        using var job = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        updateJob = job;
        updateNote = "Проверяем архив и готовим новую папку…";
        ShowUpdateState();
        IsEnabled = false;
        try
        {
            await Task.Run(() => package.Prepare(job.Token), job.Token);
            if (exiting) { package.Discard(); return; }
            await package.StartWorker(restart);
            quitting = true;
            Close();
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            package.Discard();
            pendingUpdate = null;
            if (exiting) return;
            IsEnabled = true;
            installingUpdate = false;
            updateJob = null;
            updateNote = "Не удалось подготовить обновление. Текущая версия сохранена. Распакуйте ZIP в отдельную папку с правом записи.";
            Reopen();
            Switch(View.Updates);
        }
    }

    private void RenderUpdates()
    {
        var build = Section("ULTAX KVM   ·   " + InstalledVersion,
            "Windows x64     ·     " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription +
            (InstalledVersion.Contains('-') ? "     ·     Тестовая сборка" : "     ·     Стабильная сборка"));
        var row = Row(build);
        AddButton(row, "Проверить обновления", () => _ = FetchUpdate(false), true)
            .IsEnabled = updateJob == null && pendingUpdate == null;
        AddButton(row, "Открыть GitHub", () =>
        {
            try { Process.Start(new ProcessStartInfo(UpdateRelease.Repository + "/releases/latest") { UseShellExecute = true }); }
            catch (Exception e) when (IsUpdateError(e)) { Footer.Text = "Не удалось открыть браузер."; }
        });
        var card = Section(latest == null ? "Стабильный выпуск" : $"GitHub Latest   ·   {latest.Version}", updateNote);
        updateBar = null;
        progressText = null;
        if (downloadPercent is int percent)
        {
            updateBar = new() { Height = 6, Value = percent, Maximum = 100, Margin = new(0,14,0,6),
                Foreground = Paint.B("#F2C681"), Background = Paint.B("#363D49"), BorderThickness = new(0) };
            System.Windows.Automation.AutomationProperties.SetName(updateBar, "Загрузка обновления");
            card.Children.Add(updateBar);
            progressText = Text($"{percent} %");
            card.Children.Add(progressText);
        }
        if (pendingUpdate != null && !installingUpdate)
        {
            var actions = Row(card);
            AddButton(actions, "Обновить и перезапустить", () => _ = InstallUpdate(true), true);
            AddButton(actions, "Отменить установку", CancelUpdate);
        }
        else if (updateJob != null && !installingUpdate) AddButton(Row(card), "Отмена", CancelUpdate);
        else if (!installingUpdate && latest?.NewerThan(InstalledVersion) == true)
            AddButton(Row(card), "Скачать для установки при выходе", () => _ = FetchUpdate(true), true);
        var auto = Section("Автоматическое обновление",
            "Если включить эту настройку, программа проверит GitHub при запуске и затем каждые 12 часов. Новый стабильный выпуск загрузится автоматически. " +
            "Команда «Выйти» устанавливает его. Сворачивание и закрытие в трей сохраняют сеанс.");
        AddButton(Row(auto), book.AutoUpdate ? "Автообновление  ·  Вкл" : "Автообновление  ·  Выкл",
            AutoUpdateClick, book.AutoUpdate).IsEnabled = !unreadable && updateJob == null;
        Section("Файлы и настройки", "Настройка общая для всех профилей этого ПК. Храните приложение в отдельной папке. " +
            "Нужны права записи в родительскую папку. Предыдущая версия останется рядом в .ULTAX-update-…\\previous. " +
            "Профили и полученные файлы сохраняются.");
    }

    private void PreviewUpdates(int page)
    {
        if (page > 64) latest = new(new Version(0, 1, 5), 66810140, new('a', 64));
        if (page == 65) updateNote = "Доступна новая версия · 63,7 МиБ.";
        if (page == 66)
        {
            book.AutoUpdate = true;
            updateJob = new();
            downloadPercent = 62;
            updateNote = "Загрузка обновления. После загрузки программа проверит SHA-256.";
        }
        if (page == 67)
        {
            pendingUpdate = new(latest!, AppContext.BaseDirectory);
            updateNote = "Архив проверен. Установка пройдёт при полном выходе из ULTAX KVM.";
        }
        Switch(View.Updates);
    }
}
