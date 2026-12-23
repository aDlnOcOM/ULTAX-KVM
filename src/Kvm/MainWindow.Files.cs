using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    private sealed record DropRequest(Guid Profile, Guid Device, DeskLayout Layout, int Route, int Offset,
        FileSource[] Sources, Link Session, ClipAccess Permission, int Revision);

    private readonly FileInbox Inbox = new(Path.Combine(Path.GetDirectoryName(SettingsFile)!, "Inbox"));
    private readonly Queue<DropRequest> fileQueue = new();
    private readonly Dictionary<string, FileCard> readyCards = [];
    private FileCourier? courier;
    private ParcelJob? fileJob;
    private FileCard? liveCard;
    private Task<ParcelResult>? fileWorker;
    private string fileNotice = "";
    private DropRequest? failedDrop;
    private TextBlock? fileStatus;
    private long hoveredUntil;
    private int inboxPage;

    private void ConnectFiles(Link session, PairedConnection pair, IPAddress local, IPAddress peer)
    {
        if (!session.SupportsFiles) return;
        session.SetInboxLimit(inboxMiB);
        courier = new FileCourier(pair, session, local, peer, Inbox);
        session.ParcelOffered += job => Dispatcher.InvokeAsync(() =>
        {
            if (link != session || courier == null || job.Stop.IsCancellationRequested) return;
            if (!job.Track.IsCurrent()) { session.EndParcel(job, ParcelError.Layout); return; }
            _ = RunFile(session, courier, job, null);
        });
    }

    private void DisconnectFiles()
    {
        courier = null;
        fileQueue.Clear();
        failedDrop = null;
        CloseDropZone();
    }

    private void RefreshFiles()
    {
        if (current == View.Clipboard && !exiting) Switch(current);
    }

    private void UpdateFileStatus()
    {
        if (fileStatus == null) return;
        string text = fileJob == null ? fileNotice : fileJob.Meter is not { } m ? "Открываем канал файлов…" :
            $"{m.Name}    ·    {FileCard.SizeLabel(m.Done)} из {FileCard.SizeLabel(m.Total)}";
        if (fileQueue.Count > 0) text += $"    ·    В очереди {fileQueue.Count}";
        if (fileStatus.Text != text) fileStatus.Text = text;
    }

    private void FileError(ParcelError error, Action? retry = null)
    {
        if (exiting) return;
        fileNotice = FileCard.Describe(error);
        var card = new FileCard();
        card.Result(error, retry);
        card.Place(null, 0);
        UpdateFileStatus();
    }

    private void RetryFile(DropRequest request)
    {
        var session = link;
        if (session == null || selectedId != request.Profile || Selected?.DeviceId != request.Device ||
            session.Desk.Plan?.Map is not { } map || !map.Panels.SequenceEqual(request.Layout.Panels) ||
            !session.Edges.Ready || !session.SupportsFiles || !session.Access.Send)
        {
            FileError(ParcelError.Layout);
            return;
        }
        try
        {
            var sources = request.Sources.Select(f => FileSource.Inspect(f.Path)).ToArray();
            EnqueueFile(request with { Session = session, Permission = session.Access,
                Revision = session.Desk.Revision, Sources = sources });
        }
        catch (Exception e) when (TransferError(e)) { FileError(ParcelError.Changed); }
    }

    private void EnqueueFile(DropRequest request)
    {
        if (request.Session != link || request.Profile != selectedId || request.Device != Selected?.DeviceId)
        {
            FileError(ParcelError.Layout);
            return;
        }
        if (fileQueue.Count >= 8) { FileError(ParcelError.Busy); return; }
        failedDrop = null;
        fileQueue.Enqueue(request);
        PumpFiles();
        UpdateFileStatus();
    }

    private void PumpFiles()
    {
        if (exiting || fileJob != null || link is not { SupportsFiles: true } session || courier == null ||
            session.TransferringFiles) return;
        while (fileQueue.TryDequeue(out var request))
        {
            if (session != request.Session || selectedId != request.Profile || Selected?.DeviceId != request.Device) continue;
            var track = session.Edges.Routes.ById(request.Route);
            if (session.Access != request.Permission || !session.Access.Send)
            {
                fileNotice = FileCard.Describe(ParcelError.Denied);
                continue;
            }
            if (track == null || !track.IsCurrent() ||
                session.BeginParcel(track, request.Revision, request.Offset, request.Permission) is not { } job)
            {
                FileError(ParcelError.Layout);
                continue;
            }
            _ = RunFile(session, courier, job, request);
            return;
        }
    }

    private async Task RunFile(Link session, FileCourier transport, ParcelJob job, DropRequest? request)
    {
        var card = new FileCard();
        fileJob = job;
        liveCard = card;
        card.Transfer(job, () => session.EndParcel(job, ParcelError.Cancelled));
        card.Place(job.Track, job.Offset);
        var worker = Task.Run(() => transport.Run(job, request?.Sources));
        fileWorker = worker;
        RefreshFiles();
        var result = await worker;
        if (fileJob == job)
        {
            card = liveCard ?? card;
            fileJob = null;
            liveCard = null;
            fileWorker = null;
        }
        if (exiting) return;
        if (result.Batch is { } batch)
        {
            fileNotice = $"Получено файлов — {batch.Paths.Length}. Копии доступны в меню трея.";
            receivedFolder = batch.Folder;
            if (card.IsVisible) ShowBatch(batch, card, job.Track, job.Offset);
            else tray?.Notify(fileNotice);
        }
        else
        {
            fileNotice = FileCard.Describe(result.Error);
            if (session == link && result.Error != ParcelError.None) failedDrop = request;
            Action? retry = result.Error != ParcelError.None && request != null ? () => RetryFile(request) : null;
            if (card.IsVisible) card.Result(result.Error, retry);
            else if (result.Error != ParcelError.None) tray?.Notify(fileNotice);
        }
        PumpFiles();
        RefreshFiles();
    }

    private void ShowBatch(FileBatch batch, FileCard? card = null, EdgeTrack? track = null, int offset = 0)
    {
        if (readyCards.TryGetValue(batch.Folder, out var existing))
        {
            existing.Activate();
            return;
        }
        card ??= new FileCard();
        readyCards.Add(batch.Folder, card);
        card.Closed += (_,_) => readyCards.Remove(batch.Folder);
        card.Ready(batch, _ => RefreshFiles());
        card.Place(track, offset);
    }

    private void RenderFiles()
    {
        var panel = Section("Файлы через стык", "Перетащите до 32 локальных файлов к зелёному участку края. Отпустите в области передачи. На втором ПК перетащите готовую карточку в папку или окно приложения. Папки и ярлыки не передаются. Исходные файлы сохранятся.");
        panel.Children.Add(Text("Лимит приёма за одну передачу в этом профиле"));
        var limits = Row(panel);
        foreach (var value in new[] { 0, 32, 1024, 8192, 65536 })
        {
            string label = value == 0 ? "Выкл." : FileCard.SizeLabel(value * FileInbox.MiB);
            AddButton(limits, label, () =>
            {
                inboxMiB = value;
                link?.SetInboxLimit(value);
                Switch(View.Clipboard);
                SaveOptions();
            }, value == inboxMiB);
        }
        fileStatus = Text("");
        fileStatus.Margin = new(0,10,0,0);
        panel.Children.Add(fileStatus);
        UpdateFileStatus();
        if (fileJob == null && failedDrop is { } failed && failed.Session == link)
            AddButton(Row(panel), "Повторить передачу", () => RetryFile(failed));
        if (fileJob is { } job && link is { } session)
        {
            var actions = Row(panel);
            AddButton(actions, "Показать передачу", () =>
            {
                if (liveCard?.IsVisible == true) { liveCard.Activate(); return; }
                if (fileJob != job) return;
                liveCard = new FileCard();
                liveCard.Transfer(job, () => session.EndParcel(job, ParcelError.Cancelled));
                liveCard.Place(job.Track, job.Offset);
            });
            AddButton(actions, "Отменить", () => session.EndParcel(job, ParcelError.Cancelled));
            if (fileQueue.Count > 0) AddButton(actions, "Очистить очередь", () => { fileQueue.Clear(); RefreshFiles(); });
        }
        RenderInbox();
    }

    private void RenderInbox()
    {
        FileBatch[] batches;
        try { batches = previewOnly ? [] : Inbox.List(); }
        catch (Exception e) when (TransferError(e))
        {
            Section("Входящие файлы", "Не удалось открыть папку входящих файлов.");
            return;
        }
        var panel = Section("Входящие файлы", batches.Length == 0 ? "Полученные копии появятся здесь." :
            "Откройте карточку, чтобы перетащить файл. Скрытые карточки доступны после перезапуска. Удаление копии выполняется отдельно.");
        const int page = 5;
        inboxPage = Math.Clamp(inboxPage, 0, Math.Max(0, (batches.Length - 1) / page));
        foreach (var batch in batches.Skip(inboxPage * page).Take(page))
        {
            var row = Row(panel);
            AddButton(row, "Открыть карточку", () => ShowBatch(batch));
            var name = Text(Path.GetFileName(batch.Paths[0]) + (batch.Paths.Length > 1 ? $"  +{batch.Paths.Length - 1}" : ""));
            row.SizeChanged += (_,e) => name.MaxWidth = Math.Max(80, e.NewSize.Width - 12);
            row.Children.Add(name);
        }
        if (batches.Length <= page) return;
        var pages = Row(panel);
        if (inboxPage > 0) AddButton(pages, "Назад", () => { inboxPage--; RefreshFiles(); });
        if ((inboxPage + 1) * page < batches.Length) AddButton(pages, "Далее", () => { inboxPage++; RefreshFiles(); });
    }
}
