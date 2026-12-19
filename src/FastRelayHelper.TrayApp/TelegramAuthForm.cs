namespace FastRelayHelper.TrayApp;

public sealed class TelegramAuthForm : Form
{
    private readonly TextBox _inputBox;
    private readonly Button _okButton;

    public TelegramAuthForm(string requestedStep, string? initialValue = null)
    {
        var (windowTitle, promptText, maskInput) = DescribeStep(requestedStep);

        Text = windowTitle;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? new Font("Segoe UI", 9F);
        ClientSize = new Size(430, 165);

        var rootPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 1,
            RowCount = 3
        };
        rootPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 48F));
        rootPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
        rootPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 52F));

        var promptLabel = new Label
        {
            Text = promptText,
            Dock = DockStyle.Fill,
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft
        };

        _inputBox = new TextBox
        {
            Dock = DockStyle.Top,
            UseSystemPasswordChar = maskInput,
            Text = initialValue ?? string.Empty
        };

        var buttonsPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 8, 0, 0)
        };

        var cancelButton = new Button
        {
            Text = "Отмена",
            DialogResult = DialogResult.Cancel,
            Width = 96,
            Height = 30
        };

        _okButton = new Button
        {
            Text = "Продолжить",
            DialogResult = DialogResult.OK,
            Width = 110,
            Height = 30,
            Enabled = !string.IsNullOrWhiteSpace(_inputBox.Text)
        };

        _inputBox.TextChanged += (_, _) =>
        {
            _okButton.Enabled = !string.IsNullOrWhiteSpace(_inputBox.Text);
        };

        buttonsPanel.Controls.Add(cancelButton);
        buttonsPanel.Controls.Add(_okButton);

        rootPanel.Controls.Add(promptLabel, 0, 0);
        rootPanel.Controls.Add(_inputBox, 0, 1);
        rootPanel.Controls.Add(buttonsPanel, 0, 2);

        Controls.Add(rootPanel);

        AcceptButton = _okButton;
        CancelButton = cancelButton;

        Shown += (_, _) =>
        {
            Activate();
            _inputBox.Focus();
            _inputBox.SelectAll();
        };
    }

    public string EnteredValue => _inputBox.Text.Trim();

    private static (string WindowTitle, string PromptText, bool MaskInput) DescribeStep(string step) =>
        step switch
        {
            "phone_number" => (
                "FastRelayHelper — Вход в Telegram",
                "Введите номер телефона аккаунта Telegram в международном формате (+7...):",
                false),

            "verification_code" => (
                "FastRelayHelper — Код подтверждения",
                "Введите одноразовый код входа, отправленный в Telegram или по SMS:",
                false),

            "password" => (
                "FastRelayHelper — Облачный пароль (2FA)",
                "Введите облачный пароль двухфакторной защиты Telegram (2FA):",
                true),

            "name" => (
                "FastRelayHelper — Имя профиля",
                "Введите имя профиля Telegram:",
                false),

            _ => (
                "FastRelayHelper — Авторизация Telegram",
                $"Введите требуемый параметр авторизации ({step}):",
                false)
        };
}
