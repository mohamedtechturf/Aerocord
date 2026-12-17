using System;
using System.Collections.Generic;

namespace Aerocord.Core
{
    public enum PresenceStatus
    {
        Online,
        Idle,
        DoNotDisturb,
        Invisible,
        Offline
    }

    public static class PresenceStatusHelper
    {
        public static string ToApiString(PresenceStatus s)
        {
            switch (s)
            {
                case PresenceStatus.Online: return "online";
                case PresenceStatus.Idle: return "idle";
                case PresenceStatus.DoNotDisturb: return "dnd";
                case PresenceStatus.Invisible: return "invisible";
                default: return "offline";
            }
        }

        public static PresenceStatus FromApiString(string s)
        {
            switch ((s ?? "").ToLowerInvariant())
            {
                case "online": return PresenceStatus.Online;
                case "idle": return PresenceStatus.Idle;
                case "dnd": return PresenceStatus.DoNotDisturb;
                case "invisible": return PresenceStatus.Invisible;
                default: return PresenceStatus.Offline;
            }
        }
    }

    public class DiscordUser
    {
        public string Id;
        public string Username;
        public string Discriminator; // "0" for new-style unique usernames
        public string GlobalName;
        public string AvatarHash;
        public PresenceStatus Status = PresenceStatus.Offline;
        public string CustomStatusText;

        public string AvatarUrl
        {
            get
            {
                if (string.IsNullOrEmpty(Id) || string.IsNullOrEmpty(AvatarHash)) return null;
                return "https://cdn.discordapp.com/avatars/" + Id + "/" + AvatarHash + ".png?size=128";
            }
        }

        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(GlobalName)) return GlobalName;
                if (!string.IsNullOrEmpty(Discriminator) && Discriminator != "0")
                    return Username + "#" + Discriminator;
                return Username;
            }
        }

        public static DiscordUser FromJson(JNode n)
        {
            if (n.IsNull) return null;
            return new DiscordUser
            {
                Id = n["id"].AsString(),
                Username = n["username"].AsString(""),
                Discriminator = n["discriminator"].AsString("0"),
                GlobalName = n["global_name"].AsString(null),
                AvatarHash = n["avatar"].AsString(null)
            };
        }
    }

    public enum ChannelKind
    {
        GuildText,
        GuildVoice,
        DirectMessage,
        GroupDirectMessage,
        GuildCategory,
        Other
    }

    public class DiscordChannel
    {
        public string Id;
        public string GuildId;
        public string Name;
        public ChannelKind Kind;
        public int Position;
        public string ParentId;
        public bool IsViewable = true;
        public bool CanSend = true;
        // For DMs: the other participant(s)
        public List<DiscordUser> Recipients = new List<DiscordUser>();

        public string DisplayName
        {
            get
            {
                if (Kind == ChannelKind.DirectMessage && Recipients.Count > 0)
                    return Recipients[0].DisplayName;
                if (Kind == ChannelKind.GroupDirectMessage)
                    return string.IsNullOrEmpty(Name) ? "Group Chat" : Name;
                return Name;
            }
        }

        public static ChannelKind KindFromType(int type)
        {
            switch (type)
            {
                case 0: return ChannelKind.GuildText;
                case 1: return ChannelKind.DirectMessage;
                case 2: return ChannelKind.GuildVoice;
                case 3: return ChannelKind.GroupDirectMessage;
                case 4: return ChannelKind.GuildCategory;
                default: return ChannelKind.Other;
            }
        }

        public static DiscordChannel FromJson(JNode n)
        {
            var c = new DiscordChannel();
            c.Id = n["id"].AsString();
            c.GuildId = n["guild_id"].AsString(null);
            c.Name = n["name"].AsString("");
            c.Kind = KindFromType((int)n["type"].AsLong(0));
            c.Position = (int)n["position"].AsLong(0);
            c.ParentId = n["parent_id"].AsString(null);
            bool everyoneDenied = false;
            bool everyoneAllowed = false;
            bool sendDenied = false;
            bool sendAllowed = false;
            foreach (var overwrite in n["permission_overwrites"].Items())
            {
                if (overwrite["id"].AsString() != "0" && overwrite["id"].AsString() != n["guild_id"].AsString(""))
                {
                    // Explicit ID overwrites are role or member based. The guild-wide @everyone
                    // overwrite is a conservative fallback until role membership is available.
                }
                if (overwrite["type"].AsLong(0) == 0)
                {
                    long allow = overwrite["allow"].AsLong(0);
                    long deny = overwrite["deny"].AsLong(0);
                    everyoneAllowed = (allow & 1024) != 0;
                    everyoneDenied = (deny & 1024) != 0;
                    sendAllowed = (allow & 2048) != 0;
                    sendDenied = (deny & 2048) != 0;
                }
            }
            c.IsViewable = everyoneAllowed || !everyoneDenied;
            c.CanSend = c.IsViewable && (sendAllowed || !sendDenied);
            foreach (var r in n["recipients"].Items())
            {
                var u = DiscordUser.FromJson(r);
                if (u != null) c.Recipients.Add(u);
            }
            return c;
        }
    }

    public class DiscordGuild
    {
        public string Id;
        public string Name;
        public string IconHash;
        public List<DiscordChannel> Channels = new List<DiscordChannel>();

        public static DiscordGuild FromJson(JNode n)
        {
            var g = new DiscordGuild();
            g.Id = n["id"].AsString();
            g.Name = n["name"].AsString("");
            g.IconHash = n["icon"].AsString(null);
            foreach (var ch in n["channels"].Items())
            {
                var c = DiscordChannel.FromJson(ch);
                c.GuildId = g.Id;
                g.Channels.Add(c);
            }
            return g;
        }
    }

    public class DiscordMessage
    {
        public string Id;
        public string ChannelId;
        public string Content;
        public DiscordUser Author;
        public DateTime Timestamp;
        public bool IsFromSelf;
        public string GuildId;
        public string GuildName;
        public string ChannelName;
        public readonly List<DiscordAttachment> Attachments = new List<DiscordAttachment>();
        public readonly List<DiscordEmbed> Embeds = new List<DiscordEmbed>();
        public readonly List<DiscordSticker> Stickers = new List<DiscordSticker>();

        public static DiscordMessage FromJson(JNode n)
        {
            var m = new DiscordMessage();
            m.Id = n["id"].AsString();
            m.ChannelId = n["channel_id"].AsString();
            m.GuildId = n["guild_id"].AsString(null);
            m.Content = n["content"].AsString("");
            m.Author = DiscordUser.FromJson(n["author"]);
            DateTime ts;
            DateTime.TryParse(n["timestamp"].AsString(""), out ts);
            m.Timestamp = ts;
            foreach (var attachment in n["attachments"].Items())
                m.Attachments.Add(DiscordAttachment.FromJson(attachment));
            foreach (var embed in n["embeds"].Items())
                m.Embeds.Add(DiscordEmbed.FromJson(embed));
            foreach (var sticker in n["sticker_items"].Items())
                m.Stickers.Add(DiscordSticker.FromJson(sticker));
            return m;
        }
    }

    public class DiscordSticker
    {
        public string Id;
        public string Name;
        public int FormatType;

        public string Url
        {
            get
            {
                string extension = FormatType == 1 ? "png" : (FormatType == 2 ? "png" : "png");
                return "https://media.discordapp.net/stickers/" + Id + "." + extension + "?size=160";
            }
        }

        public static DiscordSticker FromJson(JNode n)
        {
            return new DiscordSticker
            {
                Id = n["id"].AsString(),
                Name = n["name"].AsString("Sticker"),
                FormatType = (int)n["format_type"].AsLong(1)
            };
        }
    }

    public class DiscordAttachment
    {
        public string FileName;
        public string Url;
        public long Size;

        public static DiscordAttachment FromJson(JNode n)
        {
            return new DiscordAttachment
            {
                FileName = n["filename"].AsString("Attachment"),
                Url = n["url"].AsString(null),
                Size = n["size"].AsLong()
            };
        }
    }

    public class DiscordEmbed
    {
        public string Title;
        public string Description;
        public string Url;

        public static DiscordEmbed FromJson(JNode n)
        {
            return new DiscordEmbed
            {
                Title = n["title"].AsString(null),
                Description = n["description"].AsString(null),
                Url = n["url"].AsString(null)
            };
        }
    }
    
    public class DiscordRelationship
    {
        public DiscordUser User;
        public int Type; // 1 = friend, 2 = blocked, 3 = incoming request, 4 = outgoing request
    }
}
