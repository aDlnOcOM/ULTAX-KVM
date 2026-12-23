using System.Windows;
using System.Windows.Controls;

namespace Ultax;

public partial class MainWindow
{
    private void RenderTrustChoice(Panel panel, PairTrust trust)
    {
        if (trust.NeedsReview)
        {
            var review = Text("Прежнее доверие не подтверждено. Заново проверьте оба ПК и все группы кода.");
            review.Foreground = Paint.B("#F2C681");
            panel.Children.Add(review);
        }
        if (!trust.CanOffer || unreadable)
        {
            panel.Children.Add(Text(!trust.CanOffer ? "Для доверия обновите ULTAX KVM на обоих ПК." :
                "Доверие недоступно. Проверьте файл настроек."));
            return;
        }
        panel.Children.Add(Text("Если включить доверие на обоих ПК, повторная активация профиля разрешит управление и обмен по настройкам профиля без новой сверки кода. Звук и показ требуют отдельного согласия."));
        var row = Row(panel);
        void ShowChoice()
        {
            row.Children.Clear();
            AddButton(row, trust.Requested ? "Доверять этому ПК  ·  Вкл" : "Доверять этому ПК  ·  Выкл", () =>
            {
                if (pendingTrust != trust || approval?.Task.IsCompleted != false) return;
                trust.Requested = !trust.Requested;
                ShowChoice();
                row.Children[0].Focus();
            }, trust.Requested);
        }
        ShowChoice();
    }

    private void RevokeTrust(Guid id)
    {
        if (!book.Items.TryGetValue(id, out var item) || item.ProtectedPair == null) return;
        bool active = selectedId == id && link != null;
        string warning = active ? "Программа завершит текущий сеанс. " : "";
        if (MessageBox.Show(this, warning + "Отозвать доверие в профиле «" + item.Label +
            "»? При следующем подключении понадобится сверка кода.", "Доверенные устройства",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (!book.Items.TryGetValue(id, out var current) || current.ProtectedPair != item.ProtectedPair) return;
        if (id == selectedId && connecting != null) Cancel("");
        book.Items[id] = current with { ProtectedPair = null };
        bool saved = Persist();
        if (!saved) book.Items[id] = current;
        Switch(View.Profiles);
        Footer.Text = saved ? "Доверие отозвано. Сверьте код при следующем подключении." :
            "Отзыв не сохранён. Проверьте доступ к настройкам и повторите попытку.";
    }
}
