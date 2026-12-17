using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading.Tasks;
using System.Windows.Forms;
using Aerocord.Core;

namespace Aerocord.UI
{
    public class ChatWindowForm : Form
    {
        private const string NudgeMarker = "\uD83D\uDD14 sends a nudge!";

        private readonly DiscordChannel _channel;
        private Panel _headerPanel;
        private Panel _searchPanel;
        private RichTextBox _transcript;
        private TextBox _inputBox;
        private TextBox _searchBox;
        private Label _searchInfo;
        private Button _sendButton;
        private Button _nudgeButton;
        private Button _gifButton;
        private Button _stickerButton;
        private Label _typingLabel;
        private Image _headerAvatarImage;
        private string _headerAvatarUrl;
        private readonly HashSet<string> _displayedMessageIds = new HashSet<string>();
        private int _lastSearchIndex;
        private int _highlightStart = -1;
        private int _highlightLength;

        private DateTime _lastTypingSent = DateTime.MinValue;
        private Timer _typingClearTimer;

        private AppState App { get { return AppState.Current; } }

        public ChatWindowForm(DiscordChannel channel)
        {
            _channel = channel;
            BuildUi();
            KeyPreview = true;
            KeyDown += ChatWindowForm_KeyDown;
            Load += ChatWindowForm_Load;
            App.TypingSeen += OnTypingSeen;
            FormClosed += (s, e) => App.TypingSeen -= OnTypingSeen;
        }

        private void BuildUi()
        {
            Text = _channel.DisplayName + " - Conversation";
            ClientSize = new Size(420, 460);
            MinimumSize = new Size(320, 300);
            StartPosition = FormStartPosition.CenterParent;
            MsnTheme.StyleWindow(this);
            Icon = IconFactory.AppIcon;

            _headerPanel = new Panel { Dock = DockStyle.Top, Height = 40 };
            _headerPanel.Paint += (s, e) =>
            {
                MsnTheme.DrawVerticalGradient(e.Graphics, _headerPanel.ClientRectangle, MsnTheme.HeaderTop, MsnTheme.HeaderBottom);
                if (_headerAvatarImage != null)
                {
                    var avatarRect = new Rectangle(6, 5, 30, 30);
                    using (var path = MsnTheme.RoundedRect(avatarRect, 15))
                    {
                        var state = e.Graphics.Save();
                        try
                        {
                            e.Graphics.SetClip(path);
                            e.Graphics.DrawImage(_headerAvatarImage, avatarRect);
                        }
                        finally { e.Graphics.Restore(state); }
                    }
                    using (var b = new SolidBrush(Color.White))
                        e.Graphics.DrawString(_channel.DisplayName, MsnTheme.FontBold, b, new PointF(44, 10));
                    return;
                }
                using (var b = new SolidBrush(Color.White))
                    e.Graphics.DrawString(_channel.DisplayName, MsnTheme.FontBold, b, new PointF(10, 10));
            };
            Controls.Add(_headerPanel);

            _typingLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 18,
                Text = "",
                ForeColor = Color.DimGray,
                Font = MsnTheme.FontSmall,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(6, 0, 0, 0)
            };
            Controls.Add(_typingLabel);

            _searchPanel = new Panel { Dock = DockStyle.Top, Height = 34, Visible = false, BackColor = MsnTheme.WindowBackground };
            _searchBox = new TextBox { Location = new Point(6, 5), Width = 125, Font = MsnTheme.FontNormal };
            _searchBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    FindNext();
                }
            };
            _searchBox.TextChanged += (s, e) =>
            {
                _lastSearchIndex = 0;
                _searchInfo.Text = "";
            };
            var findButton = new Button { Text = "Next", Size = new Size(70, 24), Location = new Point(137, 4) };
            MsnTheme.StyleFlatButton(findButton);
            findButton.Click += (s, e) => FindNext();
            var closeSearchButton = new Button { Text = "×", Size = new Size(26, 24), Anchor = AnchorStyles.Top | AnchorStyles.Right, Location = new Point(Width - 36, 4) };
            MsnTheme.StyleFlatButton(closeSearchButton);
            closeSearchButton.Click += (s, e) => CloseSearch();
            _searchInfo = new Label { Location = new Point(215, 8), Size = new Size(50, 16), Font = MsnTheme.FontSmall, ForeColor = Color.DimGray };
            _searchPanel.Controls.Add(_searchBox);
            _searchPanel.Controls.Add(findButton);
            _searchPanel.Controls.Add(_searchInfo);
            _searchPanel.Controls.Add(closeSearchButton);
            _searchPanel.Resize += (s, e) => closeSearchButton.Left = _searchPanel.ClientSize.Width - closeSearchButton.Width - 6;
            Controls.Add(_searchPanel);

            var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = 110 };
            _inputBox = new TextBox
            {
                Multiline = true,
                Dock = DockStyle.Top,
                Height = 64,
                Font = MsnTheme.FontNormal,
                AcceptsReturn = true
            };
            _inputBox.KeyDown += InputBox_KeyDown;
            _inputBox.TextChanged += InputBox_TextChanged;
            bottomPanel.Controls.Add(_inputBox);

            var buttonRow = new Panel { Dock = DockStyle.Bottom, Height = 40 };
            _sendButton = new Button { Text = "Send", Size = new Size(90, 30), Location = new Point(bottomPanel.Width - 100, 5), Anchor = AnchorStyles.Top | AnchorStyles.Right };
            MsnTheme.StyleFlatButton(_sendButton);
            _sendButton.Click += async (s, e) => await SendCurrentInputAsync();

            _nudgeButton = new Button { Text = "Nudge!", Size = new Size(90, 30), Location = new Point(bottomPanel.Width - 200, 5), Anchor = AnchorStyles.Top | AnchorStyles.Right };
            MsnTheme.StyleFlatButton(_nudgeButton);
            _nudgeButton.Click += async (s, e) => await SendNudgeAsync();

            _gifButton = new Button { Text = "GIF", Size = new Size(50, 30), Location = new Point(5, 5) };
            MsnTheme.StyleFlatButton(_gifButton);
            _gifButton.Click += async (s, e) => await SendGifAsync();

            _stickerButton = new Button { Text = "Sticker", Size = new Size(64, 30), Location = new Point(61, 5) };
            MsnTheme.StyleFlatButton(_stickerButton);
            _stickerButton.Click += async (s, e) => await SendStickerAsync();

            buttonRow.Controls.Add(_sendButton);
            buttonRow.Controls.Add(_nudgeButton);
            buttonRow.Controls.Add(_gifButton);
            buttonRow.Controls.Add(_stickerButton);
            bottomPanel.Controls.Add(buttonRow);
            Controls.Add(bottomPanel);
            bottomPanel.BringToFront();

            _transcript = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.None,
                Font = MsnTheme.FontNormal,
                DetectUrls = true
            };
            _transcript.LinkClicked += Transcript_LinkClicked;
            Controls.Add(_transcript);
            _transcript.BringToFront();

            bottomPanel.Resize += (s, e) =>
            {
                _sendButton.Location = new Point(bottomPanel.Width - 100, 5);
                _nudgeButton.Location = new Point(bottomPanel.Width - 200, 5);
            };
        }

        private async void ChatWindowForm_Load(object sender, EventArgs e)
        {
            _inputBox.Focus();
            if (_channel.Recipients.Count > 0)
            {
                _headerAvatarUrl = _channel.Recipients[0].AvatarUrl;
                if (!string.IsNullOrEmpty(_headerAvatarUrl))
                {
                    _headerAvatarImage = await AvatarCache.GetAsync(_headerAvatarUrl).ConfigureAwait(true);
                    if (!IsDisposed) _headerPanel.Invalidate();
                }
            }
            if (!_channel.CanSend)
            {
                _inputBox.Enabled = false;
                _sendButton.Enabled = false;
                _nudgeButton.Enabled = false;
                _gifButton.Enabled = false;
                _stickerButton.Enabled = false;
                _gifButton.Enabled = false;
                _stickerButton.Enabled = false;
                _inputBox.Text = "";
                _inputBox.ReadOnly = true;
                _inputBox.ForeColor = Color.DimGray;
                _inputBox.Text = "You don't have permission to send messages";
            }
            try
            {
                var history = await App.Rest.GetMessagesAsync(_channel.Id, 50);
                foreach (var m in history)
                {
                    if (string.IsNullOrEmpty(m.GuildId) && !string.IsNullOrEmpty(_channel.GuildId))
                    {
                        m.GuildId = _channel.GuildId;
                        var guild = App.Guilds.FirstOrDefault(g => g.Id == _channel.GuildId);
                        if (guild != null)
                        {
                            m.GuildName = guild.Name;
                            m.ChannelName = _channel.Name;
                        }
                    }
                    AppendMessage(m, m.IsFromSelf || (App.Me != null && m.Author != null && m.Author.Id == App.Me.Id));
                }
            }
            catch (Exception ex)
            {
                AppendSystemLine("Couldn't load history: " + ex.Message);
            }
        }

        private void InputBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter && !e.Shift && _sendButton.Enabled)
            {
                e.SuppressKeyPress = true;
                _ = SendCurrentInputAsync();
            }
        }

        private void ChatWindowForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.F)
            {
                e.SuppressKeyPress = true;
                _searchPanel.Visible = true;
                _searchBox.Focus();
                _searchBox.SelectAll();
            }
            else if (e.KeyCode == Keys.Escape && _searchPanel.Visible)
            {
                CloseSearch();
            }
        }

        private void CloseSearch()
        {
            ClearSearchHighlight();
            _searchPanel.Visible = false;
            _searchInfo.Text = "";
            _transcript.Focus();
        }

        private void FindNext()
        {
            string query = _searchBox.Text;
            if (string.IsNullOrWhiteSpace(query))
            {
                _searchInfo.Text = "Enter text to search";
                return;
            }

            ClearSearchHighlight();

            int start = Math.Min(_lastSearchIndex, _transcript.TextLength);
            int found = _transcript.Find(query, start, RichTextBoxFinds.None);
            if (found < 0 && start > 0)
                found = _transcript.Find(query, 0, RichTextBoxFinds.None);
            if (found < 0)
            {
                _searchInfo.Text = "No hits";
                _lastSearchIndex = 0;
                _highlightStart = -1;
                return;
            }

            _transcript.SelectionStart = found;
            _transcript.SelectionLength = query.Length;
            _transcript.SelectionBackColor = Color.FromArgb(255, 242, 170);
            _transcript.ScrollToCaret();
            _lastSearchIndex = found + query.Length;
            _highlightStart = found;
            _highlightLength = query.Length;
            _searchInfo.Text = "Found";
        }

        private void ClearSearchHighlight()
        {
            if (_highlightStart < 0) return;
            _transcript.SelectionStart = _highlightStart;
            _transcript.SelectionLength = _highlightLength;
            _transcript.SelectionBackColor = _transcript.BackColor;
            _highlightStart = -1;
            _highlightLength = 0;
        }

        private void Transcript_LinkClicked(object sender, LinkClickedEventArgs e)
        {
            Uri uri;
            if (!Uri.TryCreate(e.LinkText, UriKind.Absolute, out uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                AppendSystemLine("Only web links can be opened.");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppendSystemLine("Couldn't open link: " + ex.Message);
            }
        }

        private async void InputBox_TextChanged(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_inputBox.Text)) return;
            if ((DateTime.UtcNow - _lastTypingSent).TotalSeconds < 4) return;
            _lastTypingSent = DateTime.UtcNow;
            try { await App.Rest.SendTypingAsync(_channel.Id); } catch { /* non-critical */ }
        }

        private async Task SendCurrentInputAsync()
        {
            string text = _inputBox.Text.Trim();
            if (string.IsNullOrEmpty(text) || !_sendButton.Enabled) return;
            _sendButton.Enabled = false;
            _inputBox.Enabled = false;
            try
            {
                var sent = await App.Rest.SendMessageAsync(_channel.Id, text);
                sent.IsFromSelf = true;
                AppendMessage(sent, true);
                _inputBox.Clear();
            }
            catch (Exception ex)
            {
                AppendSystemLine("Failed to send: " + ex.Message);
                HandleSendFailure(ex);
            }
            finally
            {
                if (!IsDisposed)
                {
                    _inputBox.Enabled = true;
                    _sendButton.Enabled = true;
                    _inputBox.Focus();
                }
            }
        }

        private async Task SendGifAsync()
        {
            if (!_channel.CanSend) return;
            using (var dialog = new Form())
            {
                dialog.Text = "Send GIF";
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.ClientSize = new Size(380, 120);
                dialog.MinimizeBox = false;
                dialog.MaximizeBox = false;
                MsnTheme.StyleWindow(dialog);
                var label = new Label { Text = "GIF URL:", Location = new Point(12, 12), AutoSize = true };
                var input = new TextBox { Location = new Point(12, 35), Width = 350 };
                var send = new Button { Text = "Send", Location = new Point(272, 72), Size = new Size(90, 28) };
                MsnTheme.StyleFlatButton(send);
                send.DialogResult = DialogResult.OK;
                dialog.AcceptButton = send;
                dialog.Controls.Add(label);
                dialog.Controls.Add(input);
                dialog.Controls.Add(send);
                if (dialog.ShowDialog(this) != DialogResult.OK) return;

                string url = input.Text.Trim();
                Uri uri;
                if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    AppendSystemLine("Enter a valid http(s) GIF URL.");
                    return;
                }
                await SendUrlMessageAsync(uri.AbsoluteUri);
            }
        }

        private async Task SendStickerAsync()
        {
            if (!_channel.CanSend || string.IsNullOrEmpty(_channel.GuildId)) return;
            try
            {
                var stickers = await App.Rest.GetGuildStickersAsync(_channel.GuildId);
                if (stickers.Count == 0)
                {
                    AppendSystemLine("This server has no stickers available.");
                    return;
                }
                using (var dialog = new Form())
                {
                    dialog.Text = "Choose a Sticker";
                    dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dialog.StartPosition = FormStartPosition.CenterParent;
                    dialog.ClientSize = new Size(360, 420);
                    MsnTheme.StyleWindow(dialog);
                    var list = new ListBox
                    {
                        Dock = DockStyle.Fill,
                        Font = MsnTheme.FontNormal
                    };
                    foreach (var sticker in stickers)
                        list.Items.Add(sticker);
                    list.DisplayMember = "Name";
                    list.DoubleClick += (s, e) => dialog.DialogResult = DialogResult.OK;
                    dialog.Controls.Add(list);
                    if (dialog.ShowDialog(this) != DialogResult.OK || list.SelectedItem == null) return;
                    var selected = (DiscordSticker)list.SelectedItem;
                    await App.Rest.SendStickerAsync(_channel.Id, selected.Id);
                }
            }
            catch (Exception ex)
            {
                HandleSendFailure(ex);
                AppendSystemLine("Couldn't send sticker: " + ex.Message);
            }
        }

        private async Task SendUrlMessageAsync(string url)
        {
            try
            {
                var sent = await App.Rest.SendMessageAsync(_channel.Id, url);
                sent.IsFromSelf = true;
                AppendMessage(sent, true);
            }
            catch (Exception ex)
            {
                HandleSendFailure(ex);
                AppendSystemLine("Failed to send GIF: " + ex.Message);
            }
        }

        private async Task SendNudgeAsync()
        {
            Shake();
            System.Media.SystemSounds.Exclamation.Play();
            try { await App.Rest.SendMessageAsync(_channel.Id, NudgeMarker); }
            catch (Exception ex)
            {
                HandleSendFailure(ex);
            }
        }

        private void HandleSendFailure(Exception ex)
        {
            var api = ex as DiscordApiException;
            bool forbidden = (api != null && (api.StatusCode == 403 || api.StatusCode == 401))
                || (ex.Message != null && (ex.Message.Contains("50013") || ex.Message.Contains("Missing Permissions")));
            if (forbidden)
            {
                _inputBox.Enabled = true;
                _inputBox.ReadOnly = true;
                _inputBox.ForeColor = Color.DimGray;
                _inputBox.Text = "You don't have permission to send messages";
                _sendButton.Enabled = false;
                _nudgeButton.Enabled = false;
                _channel.CanSend = false;
            }
        }

        /// <summary>Called by MainForm when a realtime message for this channel arrives.</summary>
        public void AppendIncoming(DiscordMessage msg)
        {
            if (msg.Content != null && msg.Content.Contains(NudgeMarker))
            {
                Shake();
                System.Media.SystemSounds.Exclamation.Play();
                AppendSystemLine((msg.Author != null ? msg.Author.DisplayName : "Someone") + " sent you a nudge!");
                return;
            }
            AppendMessage(msg, msg.IsFromSelf);
            if (WindowState == FormWindowState.Minimized || !ContainsFocus)
                System.Media.SystemSounds.Asterisk.Play();
        }

        private void AppendMessage(DiscordMessage msg, bool isSelf)
        {
            if (!string.IsNullOrEmpty(msg.Id) && !_displayedMessageIds.Add(msg.Id)) return;
            if (msg.Author != null)
            {
                string avatarUrl = msg.Author.AvatarUrl;
                if (!string.IsNullOrEmpty(avatarUrl))
                {
                    var loadAvatar = AvatarCache.GetAsync(avatarUrl);
                    loadAvatar.ContinueWith(t =>
                    {
                        if (IsDisposed) return;
                        BeginInvoke((Action)(() =>
                        {
                            _headerAvatarUrl = avatarUrl;
                            _headerAvatarImage = t.Result;
                            _headerPanel.Invalidate();
                        }));
                    }, TaskScheduler.Default);
                }
            }

            string who = isSelf ? "You" : (msg.Author != null ? msg.Author.DisplayName : "Unknown");
            Color nameColor = isSelf ? Color.FromArgb(0x0B, 0x6E, 0x0B) : MsnTheme.HeaderBottom;
            string context = "";
            if (!string.IsNullOrEmpty(msg.GuildId))
            {
                var guild = App.Guilds.FirstOrDefault(g => g.Id == msg.GuildId);
                if (guild != null)
                {
                    var channel = guild.Channels.FirstOrDefault(c => c.Id == msg.ChannelId);
                    context = guild.Name + " / " + (channel != null ? "#" + channel.Name : "channel") + "  ";
                }
            }
            if (!string.IsNullOrEmpty(context))
            {
                _transcript.SelectionStart = _transcript.TextLength;
                _transcript.SelectionColor = Color.DimGray;
                _transcript.SelectionFont = MsnTheme.FontSmall;
                _transcript.AppendText(context);
            }

            _transcript.SelectionStart = _transcript.TextLength;
            _transcript.SelectionColor = Color.Gray;
            _transcript.SelectionFont = MsnTheme.FontSmall;
            _transcript.AppendText(msg.Timestamp == default(DateTime) ? DateTime.Now.ToString("t") : msg.Timestamp.ToLocalTime().ToString("t"));
            _transcript.AppendText("  ");

            _transcript.SelectionColor = nameColor;
            _transcript.SelectionFont = MsnTheme.FontBold;
            _transcript.AppendText(who + ":\n");

            _transcript.SelectionColor = Color.Black;
            _transcript.SelectionFont = MsnTheme.FontNormal;
            if (!string.IsNullOrEmpty(msg.Content))
                _transcript.AppendText(msg.Content + "\n");

            foreach (var embed in msg.Embeds)
            {
                if (!string.IsNullOrEmpty(embed.Title))
                {
                    _transcript.SelectionColor = MsnTheme.LinkBlue;
                    _transcript.SelectionFont = MsnTheme.FontBold;
                    _transcript.AppendText(embed.Title + "\n");
                }
                _transcript.SelectionColor = Color.Black;
                _transcript.SelectionFont = MsnTheme.FontNormal;
                if (!string.IsNullOrEmpty(embed.Description))
                    _transcript.AppendText(embed.Description + "\n");
                if (!string.IsNullOrEmpty(embed.Url))
                    _transcript.AppendText(embed.Url + "\n");
            }

            foreach (var sticker in msg.Stickers)
            {
                _transcript.SelectionColor = MsnTheme.LinkBlue;
                _transcript.SelectionFont = MsnTheme.FontBold;
                _transcript.AppendText("[Sticker] " + sticker.Name + "\n");
                _transcript.SelectionFont = MsnTheme.FontSmall;
                _transcript.AppendText(sticker.Url + "\n");
            }

            foreach (var attachment in msg.Attachments)
            {
                string size = attachment.Size > 0 ? " (" + Math.Max(1, attachment.Size / 1024) + " KB)" : "";
                _transcript.SelectionColor = MsnTheme.LinkBlue;
                _transcript.SelectionFont = MsnTheme.FontSmall;
                _transcript.AppendText("[Attachment] " + attachment.FileName + size + "\n");
                if (!string.IsNullOrEmpty(attachment.Url))
                    _transcript.AppendText(attachment.Url + "\n");
            }
            _transcript.SelectionColor = Color.Black;
            _transcript.SelectionFont = MsnTheme.FontNormal;
            _transcript.AppendText("\n");

            _transcript.SelectionStart = _transcript.TextLength;
            _transcript.ScrollToCaret();
        }

        private void AppendSystemLine(string text)
        {
            _transcript.SelectionStart = _transcript.TextLength;
            _transcript.SelectionColor = Color.DarkOrange;
            _transcript.SelectionFont = MsnTheme.FontSmall;
            _transcript.AppendText(text + "\n\n");
            _transcript.ScrollToCaret();
        }

        private void OnTypingSeen(string channelId, string userId)
        {
            if (channelId != _channel.Id) return;
            if (App.Me != null && userId == App.Me.Id) return;
            if (InvokeRequired) { BeginInvoke((Action)(() => OnTypingSeen(channelId, userId))); return; }

            string typingName = "Someone";
            var friend = App.Friends.Find(r => r.User != null && r.User.Id == userId);
            if (friend != null) typingName = friend.User.DisplayName;
            else
            {
                var recipient = _channel.Recipients.Find(user => user.Id == userId);
                if (recipient != null) typingName = recipient.DisplayName;
            }
            _typingLabel.Text = typingName + " is typing...";
            if (_typingClearTimer == null)
            {
                _typingClearTimer = new Timer { Interval = 4000 };
                _typingClearTimer.Tick += (s, e) => { _typingLabel.Text = ""; _typingClearTimer.Stop(); };
            }
            _typingClearTimer.Stop();
            _typingClearTimer.Start();
        }

        /// <summary>Classic MSN "nudge" window-shake effect.</summary>
        private void Shake()
        {
            var original = Location;
            var timer = new Timer { Interval = 30 };
            int count = 0;
            var rnd = new Random();
            timer.Tick += (s, e) =>
            {
                count++;
                if (count > 12)
                {
                    timer.Stop();
                    timer.Dispose();
                    Location = original;
                    return;
                }
                Location = new Point(original.X + rnd.Next(-8, 9), original.Y + rnd.Next(-8, 9));
            };
            timer.Start();
        }
    }
}
