using System;
using System.Collections.Generic;
using System.Linq;

namespace Aerocord.Core
{
    public class AppState
    {
        public static AppState Current;

        public DiscordRestClient Rest;
        public DiscordGatewayClient Gateway;
        public DiscordVoiceClient Voice;
        public DiscordUser Me;
        public PresenceStatus MyStatus = PresenceStatus.Online;
        public string MyCustomStatus = "";

        public readonly List<DiscordGuild> Guilds = new List<DiscordGuild>();
        public readonly List<DiscordChannel> PrivateChannels = new List<DiscordChannel>();
        public readonly List<DiscordRelationship> Friends = new List<DiscordRelationship>();
        public readonly Dictionary<string, PresenceStatus> PresenceByUserId = new Dictionary<string, PresenceStatus>();
        public readonly Dictionary<string, List<DiscordMessage>> MessageCache = new Dictionary<string, List<DiscordMessage>>();

        public event Action ReadyAndPopulated;
        public event Action<DiscordMessage> MessageArrived;
        public event Action<string, PresenceStatus> PresenceChanged;
        public event Action<PresenceStatus, string> MyStatusChanged;
        public event Action<string, string> TypingSeen;
        public event Action Disconnected;

        public AppState(string token)
        {
            Rest = new DiscordRestClient(token);
            Gateway = new DiscordGatewayClient(token);
            Gateway.GuildAvailable += g =>
            {
                if (!Guilds.Any(x => x.Id == g.Id)) Guilds.Add(g);
            };
            Gateway.MessageCreated += m =>
            {
                if (string.IsNullOrEmpty(m.GuildId))
                {
                    foreach (var guild in Guilds)
                    {
                        var channel = guild.Channels.FirstOrDefault(c => c.Id == m.ChannelId);
                        if (channel != null)
                        {
                            m.GuildId = guild.Id;
                            m.GuildName = guild.Name;
                            m.ChannelName = channel.Name;
                            break;
                        }
                    }
                }
                if (!MessageCache.ContainsKey(m.ChannelId))
                    MessageCache[m.ChannelId] = new List<DiscordMessage>();
                if (!MessageCache[m.ChannelId].Any(cached => cached.Id == m.Id))
                    MessageCache[m.ChannelId].Add(m);
                MessageArrived?.Invoke(m);
            };
            Gateway.PresenceUpdated += (uid, status) =>
            {
                PresenceByUserId[uid] = status;
                PresenceChanged?.Invoke(uid, status);
            };
            Gateway.PresenceDetailsUpdated += (uid, status, customStatus) =>
            {
                PresenceByUserId[uid] = status;
                if (uid == Gateway.CurrentUserId)
                {
                    MyStatus = status;
                    MyCustomStatus = customStatus;
                    MyStatusChanged?.Invoke(status, customStatus);
                }
            };
            Gateway.TypingStarted += (cid, uid) => TypingSeen?.Invoke(cid, uid);
            Gateway.Disconnected += () => Disconnected?.Invoke();
            Gateway.Ready += async d =>
            {
                Voice = new DiscordVoiceClient(Gateway, Gateway.CurrentUserId);
                var readyUser = DiscordUser.FromJson(d["user"]);
                if (readyUser != null)
                {
                    readyUser.Status = PresenceStatus.Online;
                    Me = readyUser;
                }
                foreach (var presence in d["presences"].Items())
                {
                    string uid = presence["user"]["id"].AsString();
                    if (!string.IsNullOrEmpty(uid))
                    {
                        var status = PresenceStatusHelper.FromApiString(presence["status"].AsString("offline"));
                        PresenceByUserId[uid] = status;
                        if (uid == Gateway.CurrentUserId)
                        {
                            MyStatus = status;
                            foreach (var activity in presence["activities"].Items())
                            {
                                if ((int)activity["type"].AsLong(0) == 4)
                                    MyCustomStatus = activity["state"].AsString("");
                            }
                        }
                    }
                    foreach (var session in d["sessions"].Items())
                    {
                        if (session["status"].IsNull) continue;
                        var status = PresenceStatusHelper.FromApiString(session["status"].AsString("online"));
                        if (status != PresenceStatus.Offline)
                        {
                            MyStatus = status;
                            if (Me != null) Me.Status = status;
                            break;
                        }
                    }
                }
                await PopulateAfterReadyAsync().ConfigureAwait(false);
                ReadyAndPopulated?.Invoke();
            };
        }

        private async System.Threading.Tasks.Task PopulateAfterReadyAsync()
        {
            try
            {
                Me = await Rest.GetCurrentUserAsync().ConfigureAwait(false);
                Me.Status = MyStatus;
                Me.CustomStatusText = MyCustomStatus;
                var privateChannels = await Rest.GetPrivateChannelsAsync().ConfigureAwait(false);
                PrivateChannels.Clear();
                PrivateChannels.AddRange(privateChannels);

                try
                {
                    var relationships = await Rest.GetRelationshipsAsync().ConfigureAwait(false);
                    Friends.Clear();
                    Friends.AddRange(relationships.Where(r => r.Type == 1));
                }
                catch
                {
                    // Relationships endpoint can be unavailable in some account states; not fatal.
                }
            }
            catch (Exception)
            {
                // Surfaced to the user via Disconnected/ConnectionError handlers in MainForm.
            }
        }

        public List<DiscordMessage> GetCachedMessages(string channelId)
        {
            List<DiscordMessage> list;
            return MessageCache.TryGetValue(channelId, out list) ? list : new List<DiscordMessage>();
        }
    }
}
