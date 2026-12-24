using System.Globalization;
using Android;
using Android.App;
using Android.App.Roles;
using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.OS;
using Android.Provider;
using Android.Telephony;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.Core.Backup;
using Gheychi.Core.Mms;
using Gheychi.Core.Models;
using Gheychi.Core.Services;
using Gheychi.Core.Spam;
using SmsMessage = Gheychi.Core.Models.SmsMessage;

namespace Gheychi.App.Platforms.Android.Services;

public sealed class AndroidSmsService : ISmsService
{
    private readonly IMessageMetadataRepository? _metadataRepo;

    public AndroidSmsService(IMessageMetadataRepository? metadataRepo = null)
    {
        _metadataRepo = metadataRepo;
        Gheychi.App.Platforms.Android.Receivers.SmsDeliverReceiver.SmsReceived += _ => InvalidateSearchCaches();
        MmsEvents.RowChanged += (threadId, oldId, newId) =>
        {
            InvalidateSearchCaches();
            if (oldId > 0 && newId > 0 && oldId != newId)
                _ = _metadataRepo?.MoveAsync(oldId, newId);
        };
    }

    private static readonly string[] SmsProjection =
    [
        Telephony.Sms.InterfaceConsts.Id,
        Telephony.Sms.InterfaceConsts.ThreadId,
        Telephony.Sms.InterfaceConsts.Address,
        Telephony.Sms.InterfaceConsts.Body,
        Telephony.Sms.InterfaceConsts.Date,
        Telephony.Sms.InterfaceConsts.Read,
        Telephony.Sms.InterfaceConsts.Type,
        Telephony.Sms.InterfaceConsts.Status,
        "sub_id"
    ];

    public bool IsDefaultSmsApp()
    {
        var context = Platform.AppContext;

        // From Android 10 the SMS role is what the user grants, and what EnsureDefaultSmsAppAsync asks for. Telephony's
        // answer did not always follow it: the app held the role but still showed "not your SMS app", and the button
        // did nothing because the role was already held.
        if (OperatingSystem.IsAndroidVersionAtLeast(29)
            && context.GetSystemService(Context.RoleService) is RoleManager roles
            && roles.IsRoleHeld(RoleManager.RoleSms))
            return true;

        return Telephony.Sms.GetDefaultSmsPackage(context) == context.PackageName;
    }

    public Task<bool> EnsureDefaultSmsAppAsync()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var activity = Platform.CurrentActivity;
            var roleManager = activity?.GetSystemService(Context.RoleService) as RoleManager;
            if (activity != null && roleManager != null && !roleManager.IsRoleHeld(RoleManager.RoleSms))
            {
                // The role dialog closes at once, showing nothing, unless it can see who asked: that is only
                // known to an activity started for a result.
                var intent = roleManager.CreateRequestRoleIntent(RoleManager.RoleSms);
                activity.StartActivityForResult(intent, MainActivity.DefaultSmsRequestCode);
                return Task.FromResult(false);
            }
            return Task.FromResult(true);
        }

        var defaultSms = Telephony.Sms.GetDefaultSmsPackage(Platform.AppContext);
        if (defaultSms != Platform.AppContext.PackageName)
        {
            var intent = new Intent(Telephony.Sms.Intents.ActionChangeDefault);
            intent.PutExtra(Telephony.Sms.Intents.ExtraPackageName, Platform.AppContext.PackageName);
            Platform.CurrentActivity?.StartActivity(intent);
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task<bool> EnsurePermissionsAsync()
    {
        var smsStatus = await Permissions.CheckStatusAsync<SmsPermission>();
        if (smsStatus != PermissionStatus.Granted)
            smsStatus = await Permissions.RequestAsync<SmsPermission>();

        var contactStatus = await Permissions.CheckStatusAsync<ContactsPermission>();
        if (contactStatus != PermissionStatus.Granted)
            await Permissions.RequestAsync<ContactsPermission>();

        // Not awaited: the inbox must not wait for a notification prompt the user may take a while to answer.
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            _ = EnsureNotificationPermissionAsync();

        return smsStatus == PermissionStatus.Granted;
    }

    private static async Task EnsureNotificationPermissionAsync()
    {
        try
        {
            // The channel has to exist before Android 13 shows its notification prompt.
            await Task.Run(() => NotificationChannels.Ensure(Platform.AppContext));

            var status = await Permissions.CheckStatusAsync<NotificationsPermission>();
            if (status != PermissionStatus.Granted)
                await Permissions.RequestAsync<NotificationsPermission>();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Notification permission failed: {ex}");
        }
    }

    public Task<IReadOnlyList<SmsThread>> GetThreadsAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<SmsThread>>(() =>
        {
            var context = Platform.AppContext;
            var contactsTask = Task.Run(() => LoadContacts(context), cancellationToken);
            var canonicalAddresses = LoadCanonicalAddresses(context);
            var contactMap = contactsTask.GetAwaiter().GetResult();

            var convUri = global::Android.Net.Uri.Parse("content://mms-sms/conversations?simple=true");
            if (convUri != null)
            {
                try
                {
                    // Every column (null projection): "unread_count" and "last_sim_id" exist only in some vendors'
                    // threads table. Naming them failed the whole query on AOSP-based phones, and the fallback below
                    // left out every conversation without a recent message.
                    using var cursor = context.ContentResolver?.Query(
                        convUri,
                        null,
                        null,
                        null,
                        "date DESC");

                    if (cursor != null && cursor.Count > 0)
                    {
                        var idCol = cursor.GetColumnIndex("_id");
                        var dateCol = cursor.GetColumnIndex("date");
                        var countCol = cursor.GetColumnIndex("message_count");
                        var unreadCol = cursor.GetColumnIndex("unread_count");
                        var recipCol = cursor.GetColumnIndex("recipient_ids");
                        var snippetCol = cursor.GetColumnIndex("snippet");
                        var simCol = cursor.GetColumnIndex("last_sim_id");
                        var mixedThreads = ReadMixedThreads(context, cancellationToken);
                        var failedThreads = ReadFailedThreads(context, cancellationToken);
                        var unreadCounts = unreadCol < 0 || mixedThreads.Count > 0 ? ReadUnreadCounts(context, cancellationToken) : null;
                        var newestSims = simCol < 0 ? ReadNewestSims(context, cursor.Count, cancellationToken) : null;

                        IReadOnlyCollection<string>? ownNumbers = null;
                        var list = new List<SmsThread>(cursor.Count);
                        while (cursor.MoveToNext())
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var threadId = idCol >= 0 ? cursor.GetLong(idCol) : 0;
                            if (threadId <= 0) continue;

                            var dateMs = dateCol >= 0 ? cursor.GetLong(dateCol) : 0;
                            var msgCount = countCol >= 0 ? cursor.GetInt(countCol) : 0;
                            var recipRaw = recipCol >= 0 ? cursor.GetString(recipCol) : null;
                            var snippet = snippetCol >= 0 ? cursor.GetString(snippetCol) ?? string.Empty : string.Empty;
                            var hasFailed = failedThreads.Contains(threadId);
                            var unreadCount = unreadCol >= 0 ? cursor.GetInt(unreadCol) : unreadCounts!.GetValueOrDefault(threadId);
                            var subId = simCol >= 0
                                ? (cursor.IsNull(simCol) ? 1 : cursor.GetInt(simCol))
                                : newestSims!.GetValueOrDefault(threadId) ?? 1;

                            // With MMS in a conversation the threads table is wrong about it: the date is that of the last
                            // change, the snippet at best a subject, and the read state that of one of the two stores.
                            if (mixedThreads.TryGetValue(threadId, out var mixed))
                            {
                                dateMs = mixed.DateMs;
                                snippet = mixed.Snippet;
                                hasFailed = mixed.MmsFailed ?? hasFailed;
                                unreadCount = unreadCounts!.GetValueOrDefault(threadId) + mixed.UnreadMms;
                                if (mixed.SubId > 0)
                                    subId = mixed.SubId;
                            }

                            // A thread opened for a new conversation has no messages until the first send.
                            if (countCol >= 0 && msgCount <= 0 && mixed is null)
                                continue;

                            var address = AddressOf(context, recipRaw, canonicalAddresses, ref ownNumbers);
                            list.Add(new SmsThread(
                                threadId,
                                address,
                                NameOf(address, contactMap),
                                snippet,
                                DateTimeOffset.FromUnixTimeMilliseconds(dateMs).LocalDateTime,
                                msgCount,
                                unreadCount,
                                hasFailed,
                                subId));
                        }

                        if (list.Count > 0)
                            return mixedThreads.Count > 0 ? list.OrderByDescending(t => t.Timestamp).ToList() : list;
                    }
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Reading the conversations failed, building them from the messages: {ex}");
                }
            }

            return GetThreadsLegacy(context, contactMap, cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// The conversations whose newest message failed to send, by the same rule as the chat's bubbles. An older failure
    /// followed by a reply or a later send no longer marks the conversation. Not the threads table's "error" column: on
    /// a Samsung A30s it was set where the chat showed no failure, and the preview turned red.
    /// </summary>
    private static HashSet<long> ReadFailedThreads(Context context, CancellationToken cancellationToken)
    {
        var threads = new HashSet<long>();
        if (Telephony.Sms.ContentUri is not { } smsUri)
            return threads;

        try
        {
            var candidates = new HashSet<long>();
            using (var cursor = context.ContentResolver?.Query(
                smsUri,
                [Telephony.Sms.InterfaceConsts.ThreadId],
                $"{Telephony.Sms.InterfaceConsts.Type} = {SmsStatusHelper.TypeFailed} OR " +
                $"({Telephony.Sms.InterfaceConsts.Status} = {SmsStatusHelper.StatusFailed} AND {Telephony.Sms.InterfaceConsts.Type} IN " +
                $"({SmsStatusHelper.TypeSent}, {SmsStatusHelper.TypeOutbox}, {SmsStatusHelper.TypeQueued}))",
                null,
                null))
            {
                if (cursor == null)
                    return threads;
                while (cursor.MoveToNext())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    candidates.Add(cursor.GetLong(0));
                }
            }

            if (candidates.Count == 0)
                return threads;

            // Only the threads holding a failure are walked, newest first, and each is judged by its first row.
            using var newest = context.ContentResolver?.Query(
                smsUri,
                [Telephony.Sms.InterfaceConsts.ThreadId, Telephony.Sms.InterfaceConsts.Type, Telephony.Sms.InterfaceConsts.Status],
                $"{Telephony.Sms.InterfaceConsts.ThreadId} IN ({string.Join(",", candidates)}) AND " +
                $"{Telephony.Sms.InterfaceConsts.Type} <> {SmsStatusHelper.TypeDraft}",
                null,
                NewestFirst);
            if (newest == null)
                return threads;

            var seen = new HashSet<long>();
            while (seen.Count < candidates.Count && newest.MoveToNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var threadId = newest.GetLong(0);
                var status = newest.IsNull(2) ? SmsStatusHelper.StatusNone : newest.GetInt(2);
                if (seen.Add(threadId) && SmsStatusHelper.HasFailed(newest.GetInt(1), status))
                    threads.Add(threadId);
            }
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading failed conversations failed: {ex}");
        }

        return threads;
    }

    /// <summary>
    /// Per conversation, the unread incoming SMS: what the threads table of an AOSP provider lacks. Only the unread rows
    /// are read, so this costs next to nothing however long the history is.
    /// </summary>
    private static Dictionary<long, int> ReadUnreadCounts(Context context, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<long, int>();
        if (Telephony.Sms.ContentUri is not { } smsUri)
            return counts;

        try
        {
            using var cursor = context.ContentResolver?.Query(
                smsUri,
                [Telephony.Sms.InterfaceConsts.ThreadId],
                $"{Telephony.Sms.InterfaceConsts.Read} = 0 AND {Telephony.Sms.InterfaceConsts.Type} = {(int)SmsMessageType.Inbox}",
                null,
                null);
            if (cursor == null)
                return counts;

            while (cursor.MoveToNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var threadId = cursor.GetLong(0);
                if (threadId > 0)
                    counts[threadId] = counts.GetValueOrDefault(threadId) + 1;
            }
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading unread counts failed: {ex}");
        }

        return counts;
    }

    /// <summary>
    /// Per conversation, the SIM of its newest message: what the threads table of an AOSP provider lacks. Newest first,
    /// two columns, and it stops once every one of the <paramref name="threads"/> conversations has been seen.
    /// </summary>
    private static Dictionary<long, int?> ReadNewestSims(Context context, int threads, CancellationToken cancellationToken)
    {
        var sims = new Dictionary<long, int?>();
        if (Telephony.Sms.ContentUri is not { } smsUri)
            return sims;

        try
        {
            using var cursor = context.ContentResolver?.Query(
                smsUri,
                [Telephony.Sms.InterfaceConsts.ThreadId, "sub_id"],
                null,
                null,
                NewestFirst);
            if (cursor == null)
                return sims;

            while (sims.Count < threads && cursor.MoveToNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var threadId = cursor.GetLong(0);
                if (threadId > 0 && !sims.ContainsKey(threadId))
                    sims[threadId] = cursor.IsNull(1) ? null : cursor.GetInt(1);
            }
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A provider without sub_id: every conversation falls back to SIM 1, as before.
            System.Diagnostics.Debug.WriteLine($"Reading the SIM of each conversation failed: {ex}");
        }

        return sims;
    }

    /// <summary>A conversation that holds MMS: its newest one, and its newest SMS when that is newer still.</summary>
    private sealed record MixedThread(SmsMessage Mms, MessageRow? NewerSms, int UnreadMms)
    {
        public long DateMs => NewerSms?.DateMs ?? MmsStore.DateMsOf(Mms);
        public string Snippet => NewerSms?.Body ?? MmsStore.PreviewOf(Mms);
        public int SubId => NewerSms?.SubId ?? Mms.SubId;

        /// <summary>Null when the newest message is an SMS, which <see cref="ReadFailedThreads"/> judges.</summary>
        public bool? MmsFailed => NewerSms is null ? Mms.HasFailed : null;
    }

    // SQLite takes no condition of a thousand steps.
    private const int MixedThreadsPerQuery = 200;

    /// <summary>Every conversation with MMS. None when either store gives no answer: the list is then what the SMS make of it.</summary>
    private static Dictionary<long, MixedThread> ReadMixedThreads(Context context, CancellationToken cancellationToken)
    {
        var threads = new Dictionary<long, MixedThread>();
        if (!MmsStore.HasAny(context) || Telephony.Sms.ContentUri is not { } smsUri)
            return threads;

        try
        {
            var newestMms = MmsStore.NewestByThread(context, cancellationToken);
            if (newestMms.Count == 0)
                return threads;

            var unreadMms = MmsStore.UnreadByThread(context);
            var newerIds = new List<long>();
            foreach (var chunk in newestMms.Chunk(MixedThreadsPerQuery))
            {
                // Not the whole conversations: one without any SMS would have every row of the others walked. In the chat an
                // MMS stands after an SMS of the same moment, see MessageMerge.
                var newer = string.Join(" OR ", chunk.Select(t =>
                    $"({Telephony.Sms.InterfaceConsts.ThreadId} = {t.Key} AND {Telephony.Sms.InterfaceConsts.Date} > {MmsStore.DateMsOf(t.Value)})"));
                // Without the texts: of a conversation whose last MMS is long ago many rows are walked.
                using var cursor = context.ContentResolver?.Query(
                    smsUri,
                    [Telephony.Sms.InterfaceConsts.ThreadId, Telephony.Sms.InterfaceConsts.Id],
                    $"({newer}) AND {Telephony.Sms.InterfaceConsts.Type} <> {SmsStatusHelper.TypeDraft}",
                    null,
                    NewestFirst) ?? throw new InvalidOperationException("The SMS store gave no answer.");
                var seen = new HashSet<long>();
                while (seen.Count < chunk.Length && cursor.MoveToNext())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (seen.Add(cursor.GetLong(0)))
                        newerIds.Add(cursor.GetLong(1));
                }
            }

            var newerSms = new Dictionary<long, MessageRow>();
            if (newerIds.Count > 0)
            {
                ForEachMessage(context, $"{Telephony.Sms.InterfaceConsts.Id} IN ({string.Join(",", newerIds)})", null, int.MaxValue, cancellationToken, row =>
                {
                    newerSms[row.ThreadId] = row;
                    return true;
                });
            }

            foreach (var (threadId, mms) in newestMms)
                threads[threadId] = new MixedThread(mms, newerSms.TryGetValue(threadId, out var sms) ? sms : null, unreadMms.GetValueOrDefault(threadId));
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading the conversations with MMS failed: {ex}");
            threads.Clear();
        }

        return threads;
    }

    private static IReadOnlyList<SmsThread> GetThreadsLegacy(Context context, Dictionary<string, string> contactMap, CancellationToken cancellationToken)
    {
        var dict = new Dictionary<long, ThreadBuilder>();
        var smsUri = Telephony.Sms.ContentUri;
        if (smsUri == null)
            return Array.Empty<SmsThread>();

        try
        {
            using var cursor = context.ContentResolver?.Query(
                smsUri,
                SmsProjection,
                null,
                null,
                "date DESC");

            if (cursor == null)
                return Array.Empty<SmsThread>();

            var idCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Id);
            var threadIdCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.ThreadId);
            var addressCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Address);
            var bodyCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Body);
            var dateCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Date);
            var readCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Read);
            var typeCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Type);
            var statusCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Status);
            var subIdCol = cursor.GetColumnIndex("sub_id");

            while (cursor.MoveToNext())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var threadId = threadIdCol >= 0 ? cursor.GetLong(threadIdCol) : 0;
                if (threadId <= 0) continue;
                var read = readCol >= 0 ? cursor.GetInt(readCol) : 1;
                var type = typeCol >= 0 ? cursor.GetInt(typeCol) : 1;
                var status = statusCol >= 0 ? cursor.GetInt(statusCol) : 0;

                if (!dict.TryGetValue(threadId, out var builder))
                {
                    var address = addressCol >= 0 ? cursor.GetString(addressCol) ?? string.Empty : string.Empty;
                    var body = bodyCol >= 0 ? cursor.GetString(bodyCol) ?? string.Empty : string.Empty;
                    var dateMs = dateCol >= 0 ? cursor.GetLong(dateCol) : 0;
                    var subId = subIdCol >= 0 && !cursor.IsNull(subIdCol) ? cursor.GetInt(subIdCol) : 1;

                    builder = new ThreadBuilder
                    {
                        ThreadId = threadId,
                        Address = address,
                        Snippet = body,
                        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(dateMs).LocalDateTime,
                        TotalCount = 1,
                        UnreadCount = (read == 0 && type == (int)SmsMessageType.Inbox) ? 1 : 0,
                        HasFailed = SmsStatusHelper.HasFailed(type, status),
                        SubId = subId
                    };
                    dict[threadId] = builder;
                }
                else
                {
                    builder.TotalCount++;
                    if (read == 0 && type == (int)SmsMessageType.Inbox)
                        builder.UnreadCount++;
                }
            }
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Building the conversations from the messages failed: {ex}");
            return Array.Empty<SmsThread>();
        }

        var mixedThreads = ReadMixedThreads(context, cancellationToken);
        if (mixedThreads.Count > 0)
        {
            var addresses = MmsStore.Addresses(context, mixedThreads.Values.Select(m => MmsRowId.ToStore(m.Mms.Id)));
            foreach (var (threadId, mixed) in mixedThreads)
            {
                if (!dict.TryGetValue(threadId, out var builder))
                {
                    var address = addresses.GetValueOrDefault(MmsRowId.ToStore(mixed.Mms.Id)) ?? string.Empty;
                    dict[threadId] = builder = new ThreadBuilder { ThreadId = threadId, Address = address, SubId = 1 };
                }

                builder.Snippet = mixed.Snippet;
                builder.Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(mixed.DateMs).LocalDateTime;
                builder.HasFailed = mixed.MmsFailed ?? builder.HasFailed;
                builder.UnreadCount += mixed.UnreadMms;
                // At least the one read here; only used to tell whether removing its SMS would empty the conversation.
                builder.TotalCount++;
                if (mixed.SubId > 0)
                    builder.SubId = mixed.SubId;
            }
        }

        var groups = ReadGroups(context, out _);
        var list = new List<SmsThread>(dict.Count);
        foreach (var b in dict.Values)
        {
            var address = groups.GetValueOrDefault(b.ThreadId) ?? b.Address;
            list.Add(new SmsThread(
                b.ThreadId,
                address,
                NameOf(address, contactMap),
                b.Snippet,
                b.Timestamp,
                b.TotalCount,
                b.UnreadCount,
                b.HasFailed,
                b.SubId));
        }

        return mixedThreads.Count > 0 ? list.OrderByDescending(t => t.Timestamp).ToList() : list;
    }


    private readonly record struct MessageRow(long Id, long ThreadId, string Address, string Body, long DateMs, bool IsRead, int SubId);

    private sealed class SearchMatch
    {
        public required MessageRow Newest { get; init; }
        public int Count { get; set; }
    }

    /// <summary>
    /// Searches conversations. Text is matched with a plain LIKE over the SMS table (the
    /// provider's FTS search URI only matches whole-word prefixes and is missing on many devices);
    /// contact name / number matches are added on top. The active filter combines with the text
    /// instead of replacing it.
    /// </summary>
    public Task<IReadOnlyList<SearchResultChat>> SearchChatsAsync(SearchQuery query, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<SearchResultChat>>(async () =>
        {
            var context = Platform.AppContext;
            var archivedIds = GetArchivedThreadIds();
            var variants = SearchTextHelper.BuildVariants(query.Text);
            var hasText = variants.Count > 0;
            var kind = query.FilterKind;

            var threads = new Dictionary<long, SmsThread>();
            foreach (var t in await GetThreadsForSearchAsync(cancellationToken).ConfigureAwait(false))
                threads[t.ThreadId] = t;

            var starredIds = await GetStarredMessageIdsAsync().ConfigureAwait(false);
            var starredThreadIds = GetStarredThreadIds(context, starredIds, cancellationToken);

            var simSubIds = new HashSet<int>();
            if (kind == SearchFilterKind.Sim)
            {
                var slotMap = await GetSimSlotMapAsync().ConfigureAwait(false);
                foreach (var (subId, slot) in slotMap)
                {
                    if (query.SimSlot.HasValue && slot == query.SimSlot.Value)
                        simSubIds.Add(subId);
                }

                if (simSubIds.Count == 0)
                    return [];
            }

            if (kind == SearchFilterKind.Starred && starredIds.Count == 0)
                return [];

            var matches = new Dictionary<long, SearchMatch>();
            var messageLevel = hasText || kind is SearchFilterKind.Unread or SearchFilterKind.Starred or SearchFilterKind.Sim;
            if (messageLevel)
            {
                var rows = GetMessageRows(context, query, variants, simSubIds, starredIds, cancellationToken);
                foreach (var row in rows)
                {
                    if (archivedIds.Contains(row.ThreadId) && !query.IncludeArchivedAndSpam)
                        continue;

                    if (matches.TryGetValue(row.ThreadId, out var match))
                    {
                        match.Count++;
                        if (row.DateMs > match.Newest.DateMs)
                            matches[row.ThreadId] = new SearchMatch { Newest = row, Count = match.Count };
                    }
                    else
                    {
                        matches[row.ThreadId] = new SearchMatch { Newest = row, Count = 1 };
                    }
                }
            }

            var contactMap = LoadContacts(context);
            var candidates = new Dictionary<long, SmsThread>();

            foreach (var (threadId, match) in matches)
            {
                if (!threads.TryGetValue(threadId, out var thread))
                    thread = ThreadFromMessage(match.Newest, contactMap);
                candidates[threadId] = thread;
            }

            if (hasText && kind != SearchFilterKind.Starred)
            {
                foreach (var thread in threads.Values)
                {
                    if (candidates.ContainsKey(thread.ThreadId))
                        continue;
                    if (archivedIds.Contains(thread.ThreadId) && !query.IncludeArchivedAndSpam)
                        continue;
                    if (!SearchTextHelper.ContainsAny(thread.ContactName, variants) && !AddressMatches(thread.Address, variants))
                        continue;
                    if (kind == SearchFilterKind.Unread && thread.UnreadCount == 0)
                        continue;
                    if (kind == SearchFilterKind.Sim && !simSubIds.Contains(thread.SubId))
                        continue;

                    candidates[thread.ThreadId] = thread;
                }
            }
            else if (!messageLevel)
            {
                foreach (var thread in threads.Values)
                {
                    if (archivedIds.Contains(thread.ThreadId) && !query.IncludeArchivedAndSpam)
                        continue;
                    candidates[thread.ThreadId] = thread;
                }
            }

            var results = new List<SearchResultChat>(candidates.Count);
            foreach (var (threadId, thread) in candidates)
            {
                // An alphanumeric sender carries its own id as ContactName, which does not make it a saved contact.
                var isKnown = !PhoneNumberNormalizer.IsAlphanumeric(thread.Address) && !string.IsNullOrWhiteSpace(thread.ContactName);
                if (kind == SearchFilterKind.Known && !isKnown)
                    continue;
                if (kind == SearchFilterKind.Unknown && isKnown)
                    continue;

                var hasMatch = matches.TryGetValue(threadId, out var match);
                var newest = match?.Newest;
                var timestamp = hasMatch ? DateTimeOffset.FromUnixTimeMilliseconds(newest!.Value.DateMs).LocalDateTime : thread.Timestamp;

                results.Add(new SearchResultChat(
                    threadId,
                    hasMatch ? newest!.Value.Id : 0,
                    thread.Address,
                    thread.ContactName,
                    hasMatch ? newest!.Value.Body : thread.Snippet,
                    timestamp,
                    hasMatch && newest!.Value.SubId > 0 ? newest.Value.SubId : thread.SubId,
                    hasMatch ? match!.Count : 1,
                    thread.UnreadCount == 0,
                    archivedIds.Contains(threadId),
                    false,
                    starredThreadIds.Contains(threadId),
                    isKnown,
                    hasText && kind != SearchFilterKind.Starred &&
                        (SearchTextHelper.ContainsAny(thread.ContactName, variants) || AddressMatches(thread.Address, variants))));
            }

            if (!hasText)
                return results.OrderByDescending(r => r.Timestamp).ToList();

            // Conversations whose title (contact name, or the number when unsaved) matches come first,
            // best match first; message-only hits follow, newest first.
            return results
                .Select(r => (Result: r, Rank: TitleRank(r.ContactName, r.Address, variants)))
                .OrderBy(x => x.Rank)
                .ThenByDescending(x => x.Result.Timestamp)
                .Select(x => x.Result)
                .ToList();
        }, cancellationToken);

    private static int TitleRank(string? contactName, string address, IReadOnlyList<string> variants)
    {
        if (!string.IsNullOrWhiteSpace(contactName))
            return SearchTextHelper.TitleRank(contactName, variants);

        // Unsaved number: the number is the title. Local "0912..." vs stored "+98912..." still counts.
        var rank = SearchTextHelper.TitleRank(address, variants);
        return rank == SearchTextHelper.NoTitleMatch && AddressMatches(address, variants) ? 3 : rank;
    }

    /// <summary>
    /// Lists every link (or place) found in message bodies, newest first, one row per occurrence.
    /// The provider query only narrows the candidate rows; detection and the optional text filter
    /// run in code so the rules stay testable.
    /// </summary>
    public Task<IReadOnlyList<SearchResultLink>> SearchLinksAsync(SearchQuery query, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<SearchResultLink>>(async () =>
        {
            var context = Platform.AppContext;
            var archivedIds = GetArchivedThreadIds();
            var variants = SearchTextHelper.BuildVariants(query.Text);
            var places = query.FilterKind == SearchFilterKind.Places;

            var threads = new Dictionary<long, SmsThread>();
            foreach (var t in await GetThreadsForSearchAsync(cancellationToken).ConfigureAwait(false))
                threads[t.ThreadId] = t;

            var contactMap = LoadContacts(context);
            var linkRows = GetLinkRows(context, places, cancellationToken);
            var chatByThread = new Dictionary<long, SmsThread>();
            var results = new List<SearchResultLink>();

            foreach (var linkRow in linkRows)
            {
                var row = linkRow.Row;
                var archived = archivedIds.Contains(row.ThreadId);
                if (archived && !query.IncludeArchivedAndSpam)
                    continue;

                if (!chatByThread.TryGetValue(row.ThreadId, out var chat))
                {
                    chat = threads.TryGetValue(row.ThreadId, out var known) ? known : ThreadFromMessage(row, contactMap);
                    chatByThread[row.ThreadId] = chat;
                }

                var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(row.DateMs).LocalDateTime;
                foreach (var item in linkRow.Items)
                {
                    if (variants.Count > 0 &&
                        !SearchTextHelper.ContainsAny(item.Title, variants) &&
                        !SearchTextHelper.ContainsAny(item.Host, variants) &&
                        !SearchTextHelper.ContainsAny(chat.ContactName, variants) &&
                        !AddressMatches(chat.Address, variants))
                        continue;

                    results.Add(new SearchResultLink(
                        row.ThreadId,
                        row.Id,
                        chat.Address,
                        chat.ContactName,
                        item.Title,
                        item.Host,
                        item.OpenUrl,
                        timestamp,
                        row.SubId > 0 ? row.SubId : chat.SubId,
                        archived));
                }
            }

            return results;
        }, cancellationToken);

    /// <summary>
    /// Every message body of one conversation, newest first: the same order and rows the chat pages through,
    /// so a row's position is how many rows the chat must load to show it.
    /// </summary>
    public Task<IReadOnlyList<ThreadTextRow>> GetThreadTextRowsAsync(long threadId, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<ThreadTextRow>>(() =>
        {
            var context = Platform.AppContext;
            var rows = new List<ThreadTextRow>();
            ForEachMessage(
                context,
                $"{Telephony.Sms.InterfaceConsts.ThreadId} = ?",
                [threadId.ToString()],
                int.MaxValue,
                cancellationToken,
                row =>
                {
                    rows.Add(new ThreadTextRow(row.Id, row.DateMs, row.Body));
                    return true;
                });

            var mms = MmsStore.ReadTextRows(context, threadId, cancellationToken);
            return mms.Count > 0 ? MessageMerge.NewestFirst(rows, mms) : rows;
        }, cancellationToken);

    // ---- Search caches -------------------------------------------------------------------------
    // Every keystroke used to re-scan the whole SMS table and reload the thread list. Typing "hel"
    // then "hell" can only narrow the earlier matches, so those rows are kept and filtered in memory.
    // Anything that changes messages drops the caches (InvalidateSearchCaches).

    private const long SearchCacheTtlMs = 120_000;
    private const long ThreadsCacheTtlMs = 30_000;

    private sealed class SearchRowCache
    {
        public required string Key { get; init; }
        public required string Text { get; init; }
        public required List<MessageRow> Rows { get; init; }
        public long Tick { get; init; }
    }

    private sealed record LinkRow(MessageRow Row, IReadOnlyList<DetectedItem> Items);

    private static readonly object SearchCacheLock = new();
    private static SearchRowCache? _rowCache;
    private static List<LinkRow>? _linkRows;
    private static bool _linkRowsArePlaces;
    private static long _linkRowsTick;
    private static IReadOnlyList<SmsThread>? _threadsCache;
    private static long _threadsCacheTick;
    private static (string Signature, HashSet<long> ThreadIds)? _starredThreadsCache;
    private static List<SmsMessage>? _mmsMessages;
    private static long _mmsMessagesTick;

    // Bumped on every invalidation. A scan that started before the bump must not store its result:
    // it was read from messages that have since changed.
    private static int _cacheVersion;

    private static void InvalidateSearchCaches()
    {
        lock (SearchCacheLock)
        {
            _cacheVersion++;
            _rowCache = null;
            _linkRows = null;
            _threadsCache = null;
            _starredThreadsCache = null;
            _mmsMessages = null;
        }

        // A message from a number with no thread yet adds a canonical-address row; the 60 s cache
        // would leave that thread with an empty address.
        lock (CanonicalAddressesLock)
        {
            _cachedCanonicalAddresses = null;
        }
    }

    private static int CurrentCacheVersion()
    {
        lock (SearchCacheLock)
        {
            return _cacheVersion;
        }
    }

    /// <summary>
    /// Every MMS with its text, to be searched here: a subject is stored as bytes, and the text is spread over the parts,
    /// so the provider cannot match either.
    /// </summary>
    private static List<SmsMessage> GetMmsMessages(Context context, CancellationToken cancellationToken)
    {
        if (!MmsStore.HasAny(context))
            return [];

        int version;
        lock (SearchCacheLock)
        {
            if (_mmsMessages != null && System.Environment.TickCount64 - _mmsMessagesTick < SearchCacheTtlMs)
                return _mmsMessages;
            version = _cacheVersion;
        }

        try
        {
            var messages = MmsStore.Read(context, null, cancellationToken);
            lock (SearchCacheLock)
            {
                if (version == _cacheVersion)
                {
                    _mmsMessages = messages;
                    _mmsMessagesTick = System.Environment.TickCount64;
                }
            }
            return messages;
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading the MMS to search failed: {ex}");
            return [];
        }
    }

    private static MessageRow ToRow(SmsMessage mms) =>
        new(mms.Id, mms.ThreadId, mms.Address, MmsStore.PreviewOf(mms), MmsStore.DateMsOf(mms), mms.IsRead, mms.SubId);

    private async Task<IReadOnlyList<SmsThread>> GetThreadsForSearchAsync(CancellationToken cancellationToken)
    {
        lock (SearchCacheLock)
        {
            if (_threadsCache != null && System.Environment.TickCount64 - _threadsCacheTick < ThreadsCacheTtlMs)
                return _threadsCache;
        }

        var version = CurrentCacheVersion();
        var threads = await GetThreadsAsync(cancellationToken).ConfigureAwait(false);
        lock (SearchCacheLock)
        {
            if (version == _cacheVersion)
            {
                _threadsCache = threads;
                _threadsCacheTick = System.Environment.TickCount64;
            }
        }
        return threads;
    }

    private static HashSet<long> GetStarredThreadIds(Context context, IReadOnlyList<long> starredIds, CancellationToken cancellationToken)
    {
        if (starredIds.Count == 0)
            return [];

        var signature = StarredSignature(starredIds);
        int version;
        lock (SearchCacheLock)
        {
            if (_starredThreadsCache is { } cached && cached.Signature == signature)
                return cached.ThreadIds;
            version = _cacheVersion;
        }

        var threadIds = QueryThreadIds(context, starredIds, cancellationToken);
        lock (SearchCacheLock)
        {
            if (version == _cacheVersion)
                _starredThreadsCache = (signature, threadIds);
        }
        return threadIds;
    }

    // Count and sum alone collide ({2,3} vs {1,4}); the sum of squares tells those apart.
    private static string StarredSignature(IReadOnlyList<long> starredIds)
    {
        long sum = 0, squares = 0;
        foreach (var id in starredIds)
        {
            sum += id;
            squares = unchecked(squares + id * id);
        }
        return $"{starredIds.Count}:{sum}:{squares}";
    }

    private static List<MessageRow> GetMessageRows(
        Context context,
        SearchQuery query,
        IReadOnlyList<string> variants,
        HashSet<int> simSubIds,
        IReadOnlyList<long> starredIds,
        CancellationToken cancellationToken)
    {
        var kind = query.FilterKind;
        var hasText = variants.Count > 0;
        var text = query.Text?.Trim() ?? string.Empty;
        // Starring a message never touches the SMS provider, so the starred set is part of the key.
        var key = kind == SearchFilterKind.Starred
            ? $"{kind}|{query.SimSlot}|{StarredSignature(starredIds)}"
            : $"{kind}|{query.SimSlot}";
        var version = CurrentCacheVersion();

        if (hasText)
        {
            SearchRowCache? cached;
            lock (SearchCacheLock)
            {
                cached = _rowCache;
            }

            if (cached != null &&
                cached.Key == key &&
                System.Environment.TickCount64 - cached.Tick < SearchCacheTtlMs &&
                text.Contains(cached.Text, StringComparison.OrdinalIgnoreCase))
            {
                var narrowed = text.Equals(cached.Text, StringComparison.OrdinalIgnoreCase)
                    ? cached.Rows
                    : cached.Rows.Where(r => SearchTextHelper.ContainsAny(r.Body, variants)).ToList();

                lock (SearchCacheLock)
                {
                    _rowCache = new SearchRowCache { Key = key, Text = text, Rows = narrowed, Tick = System.Environment.TickCount64 };
                }
                return narrowed;
            }
        }

        var conditions = new List<string>();
        var args = new List<string>();

        if (hasText)
        {
            conditions.Add("(" + string.Join(" OR ", variants.Select(_ => $"{Telephony.Sms.InterfaceConsts.Body} LIKE ?")) + ")");
            args.AddRange(variants.Select(v => $"%{v}%"));
        }

        if (kind == SearchFilterKind.Unread)
            conditions.Add($"{Telephony.Sms.InterfaceConsts.Read} = 0 AND {Telephony.Sms.InterfaceConsts.Type} = {(int)SmsMessageType.Inbox}");

        if (kind == SearchFilterKind.Sim)
            conditions.Add($"sub_id IN ({string.Join(",", simSubIds)})");

        var idChunks = new List<string?>();
        if (kind == SearchFilterKind.Starred)
            idChunks.AddRange(starredIds.Chunk(400).Select(c => (string?)$"{Telephony.Sms.InterfaceConsts.Id} IN ({string.Join(",", c)})"));
        else
            idChunks.Add(null);

        var rows = new List<MessageRow>();
        foreach (var idClause in idChunks)
        {
            var all = new List<string>(conditions);
            if (idClause is not null)
                all.Add(idClause);
            var selection = all.Count == 0 ? null : string.Join(" AND ", all.Select(c => $"({c})"));

            ForEachMessage(context, selection, args.Count == 0 ? null : args.ToArray(), int.MaxValue, cancellationToken, row =>
            {
                // LIKE treats % and _ as wildcards; confirm the real substring.
                if (!hasText || SearchTextHelper.ContainsAny(row.Body, variants))
                    rows.Add(row);
                return true;
            });
        }

        var starred = kind == SearchFilterKind.Starred ? starredIds.ToHashSet() : null;
        rows.AddRange(GetMmsMessages(context, cancellationToken)
            .Where(m => (kind != SearchFilterKind.Unread || !m.IsRead)
                && (kind != SearchFilterKind.Sim || simSubIds.Contains(m.SubId))
                && (starred is null || starred.Contains(m.Id))
                && (!hasText || SearchTextHelper.ContainsAny(m.Body, variants)))
            .Select(ToRow));

        if (hasText)
        {
            lock (SearchCacheLock)
            {
                if (version == _cacheVersion)
                    _rowCache = new SearchRowCache { Key = key, Text = text, Rows = rows, Tick = System.Environment.TickCount64 };
            }
        }

        return rows;
    }

    private static List<LinkRow> GetLinkRows(Context context, bool places, CancellationToken cancellationToken)
    {
        lock (SearchCacheLock)
        {
            if (_linkRows != null && _linkRowsArePlaces == places && System.Environment.TickCount64 - _linkRowsTick < SearchCacheTtlMs)
                return _linkRows;
        }

        var version = CurrentCacheVersion();
        var body = Telephony.Sms.InterfaceConsts.Body;

        // Places also cover geo: URIs and bare coordinates ("35.7219, 51.3347").
        var selection = places
            ? $"({body} LIKE ? OR {body} LIKE ? OR {body} LIKE ? OR ({body} LIKE ? AND {body} LIKE ?))"
            : $"({body} LIKE ? OR {body} LIKE ?)";
        string[] args = places
            ? ["%http%", "%www.%", "%geo:%", "%.%", "%,%"]
            : ["%http%", "%www.%"];

        var rows = new List<LinkRow>();
        ForEachMessage(context, selection, args, int.MaxValue, cancellationToken, row =>
        {
            var found = places ? PlaceDetector.Find(row.Body) : LinkExtractor.Find(row.Body);
            if (found.Count > 0)
                rows.Add(new LinkRow(row, found));
            return true;
        });

        var smsRows = rows.Count;
        foreach (var mms in GetMmsMessages(context, cancellationToken))
        {
            var found = places ? PlaceDetector.Find(mms.Body) : LinkExtractor.Find(mms.Body);
            if (found.Count > 0)
                rows.Add(new LinkRow(ToRow(mms), found));
        }
        if (rows.Count > smsRows)
            rows = rows.OrderByDescending(r => r.Row.DateMs).ThenByDescending(r => r.Row.Id).ToList();

        lock (SearchCacheLock)
        {
            if (version == _cacheVersion)
            {
                _linkRows = rows;
                _linkRowsArePlaces = places;
                _linkRowsTick = System.Environment.TickCount64;
            }
        }
        return rows;
    }

    private async Task<IReadOnlyList<long>> GetStarredMessageIdsAsync()
    {
        if (_metadataRepo == null)
            return [];

        try
        {
            return await _metadataRepo.GetAllStarredMessageIdsAsync().ConfigureAwait(false);
        }
        catch
        {
            return [];
        }
    }

    private static SmsThread ThreadFromMessage(MessageRow row, Dictionary<string, string> contactMap)
    {
        var address = ReadGroup(Platform.AppContext, row.ThreadId, out _) ?? row.Address;
        return new SmsThread(
            row.ThreadId,
            address,
            NameOf(address, contactMap),
            row.Body,
            DateTimeOffset.FromUnixTimeMilliseconds(row.DateMs).LocalDateTime,
            1,
            row.IsRead ? 0 : 1,
            false,
            row.SubId);
    }

    private static bool AddressMatches(string address, IReadOnlyList<string> variants)
    {
        if (string.IsNullOrEmpty(address))
            return false;

        if (GroupConversation.IsGroup(address))
            return GroupConversation.People(address).Any(person => AddressMatches(person, variants));

        if (SearchTextHelper.ContainsAny(address, variants))
            return true;

        var addressDigits = new string(address.Where(char.IsAsciiDigit).ToArray());
        foreach (var variant in variants)
        {
            var queryDigits = new string(variant.Where(char.IsAsciiDigit).ToArray());
            if (queryDigits.Length < 3)
                continue;

            // 0912... typed locally must match +98912... stored internationally.
            if (addressDigits.Contains(queryDigits, StringComparison.Ordinal) ||
                (queryDigits.StartsWith('0') && addressDigits.Contains(queryDigits[1..], StringComparison.Ordinal)))
                return true;
        }

        return false;
    }

    private static HashSet<long> QueryThreadIds(Context context, IReadOnlyList<long> messageIds, CancellationToken cancellationToken)
    {
        var threadIds = new HashSet<long>();
        foreach (var chunk in messageIds.Chunk(400))
        {
            try
            {
                ForEachMessage(
                    context,
                    $"{Telephony.Sms.InterfaceConsts.Id} IN ({string.Join(",", chunk)})",
                    null,
                    chunk.Length,
                    cancellationToken,
                    row =>
                    {
                        threadIds.Add(row.ThreadId);
                        return true;
                    });
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        if (messageIds.Any(MmsRowId.IsMms))
        {
            var starred = messageIds.ToHashSet();
            threadIds.UnionWith(GetMmsMessages(context, cancellationToken).Where(m => starred.Contains(m.Id)).Select(m => m.ThreadId));
        }
        return threadIds;
    }

    // Messages with the same timestamp (a multipart burst, a restored backup) have no defined order by date alone,
    // so separate LIMIT/OFFSET pages could repeat some of them and skip others. The id makes the order total.
    private const string NewestFirst = "date DESC, _id DESC";

    private static void ForEachMessage(
        Context context,
        string? selection,
        string[]? selectionArgs,
        int maxRows,
        CancellationToken cancellationToken,
        Func<MessageRow, bool> visit)
    {
        var smsUri = Telephony.Sms.ContentUri;
        if (smsUri == null)
            return;

        using var cursor = context.ContentResolver?.Query(smsUri, SmsProjection, selection, selectionArgs, NewestFirst);
        if (cursor == null)
            return;

        var idCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Id);
        var threadCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.ThreadId);
        var addressCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Address);
        var bodyCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Body);
        var dateCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Date);
        var readCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Read);
        var subIdCol = cursor.GetColumnIndex("sub_id");

        var rows = 0;
        while (cursor.MoveToNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rows++ >= maxRows)
                break;

            var threadId = threadCol >= 0 ? cursor.GetLong(threadCol) : 0;
            if (threadId <= 0)
                continue;

            var row = new MessageRow(
                idCol >= 0 ? cursor.GetLong(idCol) : 0,
                threadId,
                addressCol >= 0 ? cursor.GetString(addressCol) ?? string.Empty : string.Empty,
                bodyCol >= 0 ? cursor.GetString(bodyCol) ?? string.Empty : string.Empty,
                dateCol >= 0 ? cursor.GetLong(dateCol) : 0,
                readCol < 0 || cursor.GetInt(readCol) != 0,
                subIdCol >= 0 && !cursor.IsNull(subIdCol) ? cursor.GetInt(subIdCol) : 0);

            if (!visit(row))
                break;
        }
    }

    public Task<IReadOnlyList<SmsMessage>> GetMessagesAsync(long threadId, int? limit = null, SmsPageCursor? olderThan = null, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<SmsMessage>>(() =>
        {
            var context = Platform.AppContext;
            var smsUri = Telephony.Sms.ContentUri;
            if (smsUri == null)
                return Array.Empty<SmsMessage>();

            var newestFirst = limit.HasValue;
            var sortOrder = newestFirst
                ? $"{NewestFirst} LIMIT {limit!.Value}"
                : "date ASC, _id ASC";
            var selection = $"{Telephony.Sms.InterfaceConsts.ThreadId} = ?";
            string[] args = [threadId.ToString()];
            if (newestFirst && olderThan is { } below)
            {
                // The same total order as NewestFirst, so no row is repeated or skipped between pages.
                selection += " AND (date < ? OR (date = ? AND _id < ?))";
                args = [threadId.ToString(), below.DateMs.ToString(), below.DateMs.ToString(), below.Id.ToString()];
            }

            try
            {
                using var cursor = context.ContentResolver?.Query(
                    smsUri,
                    SmsProjection,
                    selection,
                    args,
                    sortOrder);

                if (cursor == null)
                    return Array.Empty<SmsMessage>();

                var idCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Id);
                var addressCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Address);
                var bodyCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Body);
                var dateCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Date);
                var readCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Read);
                var typeCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Type);
                var statusCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Status);
                var subIdCol = cursor.GetColumnIndex("sub_id");

                var messages = new List<SmsMessage>(cursor.Count);
                var rawCount = 0;
                SmsPageCursor? oldest = null;
                while (cursor.MoveToNext())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    rawCount++;

                    var id = cursor.GetLong(idCol);
                    var address = cursor.GetString(addressCol) ?? string.Empty;
                    var body = cursor.GetString(bodyCol) ?? string.Empty;
                    var dateMs = cursor.GetLong(dateCol);
                    if (newestFirst || oldest is null)
                        oldest = new SmsPageCursor(dateMs, id);
                    var read = readCol >= 0 ? cursor.GetInt(readCol) : 1;
                    var type = cursor.GetInt(typeCol);
                    var status = cursor.GetInt(statusCol);
                    var subId = subIdCol >= 0 && !cursor.IsNull(subIdCol) ? cursor.GetInt(subIdCol) : 1;

                    var isOutgoing = SmsStatusHelper.IsOutgoingType(type);

                    // No answer from the radio for this long: shown as unconfirmed instead of spinning forever,
                    // and not as failed, since it may well have gone out.
                    var unconfirmed = SmsStatusHelper.IsUnconfirmed(type, dateMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    var hasFailed = SmsStatusHelper.HasFailed(type, status);
                    var isDelivered = SmsStatusHelper.IsDelivered(type, status);
                    var isSent = SmsStatusHelper.IsSent(type, status);
                    var isRead = read != 0 || isOutgoing;

                    messages.Add(new SmsMessage(
                        id,
                        threadId,
                        address,
                        body,
                        DateTimeOffset.FromUnixTimeMilliseconds(dateMs).LocalDateTime,
                        isOutgoing,
                        isDelivered,
                        hasFailed,
                        subId,
                        isRead,
                        IsSent: isSent,
                        IsUnconfirmed: unconfirmed));
                }

                // A full page of SMS leaves no place for an MMS older than all of them.
                var notBefore = messages.Count == limit ? MmsStore.DateMsOf(messages[^1]) : 0;
                var mms = MmsStore.ReadPage(context, threadId, limit, newestFirst ? olderThan : null, cancellationToken, notBefore);
                if (mms.Count > 0)
                {
                    if (!newestFirst)
                        messages.Reverse();
                    messages = MessageMerge.NewestFirst(messages, mms, limit);
                    rawCount = messages.Count;
                    oldest = new SmsPageCursor(MmsStore.DateMsOf(messages[^1]), messages[^1].Id);
                    if (!newestFirst)
                        messages.Reverse();
                }

                if (_metadataRepo != null && messages.Count > 0)
                {
                    try
                    {
                        var metaMap = _metadataRepo.GetForMessagesAsync(messages.Select(m => m.Id)).GetAwaiter().GetResult();
                        for (var i = 0; i < messages.Count; i++)
                        {
                            var msg = messages[i];
                            if (metaMap.TryGetValue(msg.Id, out var meta))
                            {
                                messages[i] = msg with
                                {
                                    IsStarred = meta.IsStarred,
                                    Reaction = meta.Reaction
                                };
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                var oldestOnPage = messages.Count > 0 ? messages.Min(m => m.Timestamp) : DateTime.MaxValue;
                List<(SmsMessage Message, ReactionParseResult Parsed)>? orphans = null;

                for (var i = messages.Count - 1; i >= 0; i--)
                {
                    var msg = messages[i];
                    // Folded away, a message with something attached would take that with it.
                    if (msg.Mms is { Attachments.Count: > 0 })
                        continue;
                    var parsed = ReactionHelper.TryParseReaction(msg.Body);
                    if (parsed.IsReaction && !string.IsNullOrEmpty(parsed.Snippet) && !string.IsNullOrEmpty(parsed.Emoji))
                    {
                        var target = ReactionHelper.FindReactionTarget(messages, msg, parsed.Snippet);

                        if (target == null)
                        {
                            // Never shown as a message of its own, even when its target is not on this page.
                            (orphans ??= []).Add((msg, parsed));
                            messages.RemoveAt(i);
                        }
                        else
                        {
                            var targetIdx = messages.IndexOf(target);
                            messages[targetIdx] = target with { Reaction = parsed.Emoji };

                            // Already stored: re-writing on every load costs a SQLite write per
                            // reaction (12 chats are pre-warmed on each list refresh).
                            if (_metadataRepo != null && target.Reaction != parsed.Emoji)
                            {
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await _metadataRepo.SetReactionAsync(target.Id, threadId, parsed.Emoji, msg.IsOutgoing);
                                    }
                                    catch
                                    {
                                    }
                                });
                            }
                            messages.RemoveAt(i);
                        }
                    }
                }

                if (orphans is not null)
                    StoreOlderReactions(context, smsUri, threadId, orphans, oldestOnPage);

                if (limit.HasValue)
                    messages.Reverse();

                return new SmsMessagePage(messages, rawCount, oldest);
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Array.Empty<SmsMessage>();
            }
        }, cancellationToken);

    /// <summary>
    /// A reaction at the top of a page may react to a message on an older page. Its target is looked up there and the
    /// reaction is stored for it, so it shows when that page is loaded; the reaction itself is not listed.
    /// </summary>
    private void StoreOlderReactions(Context context, global::Android.Net.Uri smsUri, long threadId,
        List<(SmsMessage Message, ReactionParseResult Parsed)> orphans, DateTime oldestOnPage)
    {
        if (_metadataRepo is null)
            return;

        try
        {
            var oldestMs = new DateTimeOffset(oldestOnPage).ToUnixTimeMilliseconds();
            using var cursor = context.ContentResolver?.Query(
                smsUri,
                SmsProjection,
                $"{Telephony.Sms.InterfaceConsts.ThreadId} = ? AND {Telephony.Sms.InterfaceConsts.Date} < ?",
                [threadId.ToString(), oldestMs.ToString()],
                "date DESC LIMIT 300");
            if (cursor is null)
                return;

            var idCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Id);
            var addressCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Address);
            var bodyCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Body);
            var dateCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Date);
            var typeCol = cursor.GetColumnIndex(Telephony.Sms.InterfaceConsts.Type);

            var older = new List<SmsMessage>();
            while (cursor.MoveToNext())
            {
                older.Add(new SmsMessage(
                    cursor.GetLong(idCol),
                    threadId,
                    cursor.GetString(addressCol) ?? string.Empty,
                    cursor.GetString(bodyCol) ?? string.Empty,
                    DateTimeOffset.FromUnixTimeMilliseconds(cursor.GetLong(dateCol)).LocalDateTime,
                    SmsStatusHelper.IsOutgoingType(cursor.GetInt(typeCol)),
                    false,
                    false,
                    0));
            }

            older.AddRange(MmsStore.ReadPage(context, threadId, 300, new SmsPageCursor(oldestMs, 0), CancellationToken.None, textOnly: true));
            if (older.Count == 0)
                return;

            foreach (var (reaction, parsed) in orphans)
            {
                var target = ReactionHelper.FindReactionTarget(older, reaction, parsed.Snippet!);
                if (target is null)
                    continue;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _metadataRepo.SetReactionAsync(target.Id, threadId, parsed.Emoji, reaction.IsOutgoing);
                    }
                    catch
                    {
                    }
                });
            }
        }
        catch (Exception)
        {
        }
    }

    // How long a caller waits for the radio before showing the message as still sending. The
    // send itself is not cancelled: it can still go out, and the stored row follows the real result.
    private static readonly TimeSpan SendWaitLimit = TimeSpan.FromSeconds(60);

    public Task<long> QueueOutgoingAsync(string address, string text, int subId, long threadId = 0, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (GroupConversation.IsGroup(address))
                return 0;

            var id = InsertOutgoing(Platform.AppContext, address, text, subId, finalOk: null, threadId);
            if (id > 0)
                InvalidateSearchCaches();
            return id;
        }, cancellationToken);

    /// <summary>Inserts an outgoing row: Outbox when <paramref name="finalOk"/> is null, otherwise already Sent/Failed. Returns 0 on failure.</summary>
    private static long InsertOutgoing(Context context, string address, string text, int subId, bool? finalOk, long threadId = 0)
    {
        // Called from async-void handlers: a provider failure (e.g. default-SMS role lost) must
        // not escape and kill the process.
        try
        {
            var values = new ContentValues();
            values.Put(Telephony.Sms.InterfaceConsts.Address, address);
            values.Put(Telephony.Sms.InterfaceConsts.Body, text);
            values.Put(Telephony.Sms.InterfaceConsts.Date, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            values.Put(Telephony.Sms.InterfaceConsts.Read, 1);
            if (finalOk is { } ok)
            {
                values.Put(Telephony.Sms.InterfaceConsts.Type, ok ? (int)SmsMessageType.Sent : (int)SmsMessageType.Failed);
                values.Put(Telephony.Sms.InterfaceConsts.Status, ok ? SmsStatusHelper.StatusPending : SmsStatusHelper.StatusFailed);
            }
            else
            {
                values.Put(Telephony.Sms.InterfaceConsts.Status, SmsStatusHelper.StatusPending);
            }
            if (subId > 0)
                values.Put("sub_id", subId);
            // Without it the provider picks the thread by comparing the address with the known ones, and a number written
            // differently from the one the conversation was opened with can land in another thread: the open chat stays empty.
            if (threadId > 0)
                values.Put(Telephony.Sms.InterfaceConsts.ThreadId, threadId);

            var target = finalOk.HasValue ? Telephony.Sms.Sent.ContentUri : Telephony.Sms.Outbox.ContentUri;
            var inserted = target == null ? null : context.ContentResolver?.Insert(target, values);
            return inserted == null ? 0 : ContentUris.ParseId(inserted);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Moves a stored outgoing row to its final state. <paramref name="onlyIfPending"/> leaves rows that already failed alone.</summary>
    internal static void UpdateOutgoingState(Context context, long rowId, bool ok, bool onlyIfPending = false)
    {
        try
        {
            var smsUri = Telephony.Sms.ContentUri;
            if (smsUri == null)
                return;

            var values = new ContentValues();
            values.Put(Telephony.Sms.InterfaceConsts.Type, ok ? (int)SmsMessageType.Sent : (int)SmsMessageType.Failed);
            // Accepted by the carrier is not delivered: the row waits (Pending) for the delivery report.
            values.Put(Telephony.Sms.InterfaceConsts.Status, ok ? SmsStatusHelper.StatusPending : SmsStatusHelper.StatusFailed);

            var where = onlyIfPending
                ? $"{Telephony.Sms.InterfaceConsts.Id} = ? AND {Telephony.Sms.InterfaceConsts.Type} = {(int)SmsMessageType.Outbox}"
                : $"{Telephony.Sms.InterfaceConsts.Id} = ?";
            context.ContentResolver?.Update(smsUri, values, where, [rowId.ToString()]);
        }
        catch (Exception)
        {
        }

        InvalidateSearchCaches();
        SmsSendTracker.RaiseOutgoingUpdated(rowId, ThreadIdOf(context, rowId), ok);
    }

    /// <summary>Puts the platform's result code of a failed send into the row's error_code column (API 19+).</summary>
    internal static void SetErrorCode(Context context, long rowId, int code)
    {
        try
        {
            if (Telephony.Sms.ContentUri is not { } smsUri)
                return;

            var values = new ContentValues();
            values.Put(Telephony.Sms.InterfaceConsts.ErrorCode, code);
            context.ContentResolver?.Update(smsUri, values, $"{Telephony.Sms.InterfaceConsts.Id} = ?", [rowId.ToString()]);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(SmsSendTracker.LogTag, $"Could not store error_code: {ex.Message}");
        }
    }

    public string? GetFailureReason(long messageId) => SmsFailureStore.Get(messageId);

    private static long ThreadIdOf(Context context, long rowId)
    {
        try
        {
            if (Telephony.Sms.ContentUri is not { } smsUri)
                return 0;

            using var cursor = context.ContentResolver?.Query(
                ContentUris.WithAppendedId(smsUri, rowId), [Telephony.Sms.InterfaceConsts.ThreadId], null, null, null);
            return cursor is not null && cursor.MoveToFirst() ? cursor.GetLong(0) : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public async Task<long> RestoreIncomingAsync(string address, string body, DateTime timestamp, int subId, bool read = true)
    {
        var context = Platform.AppContext;
        var millis = new DateTimeOffset(timestamp).ToUnixTimeMilliseconds();
        var threadId = await Task.Run(() => IncomingSmsHandler.Store(context, address, body, millis, subId, read));
        if (threadId > 0)
        {
            InvalidateSearchCaches();
            MainThread.BeginInvokeOnMainThread(() => Gheychi.App.Platforms.Android.Receivers.SmsDeliverReceiver.RaiseSmsReceived(threadId));
        }

        return threadId;
    }

    public Task<IReadOnlyList<long>> RestoreIncomingManyAsync(IReadOnlyList<SpamMessage> messages) =>
        Task.Run<IReadOnlyList<long>>(() =>
        {
            var context = Platform.AppContext;
            var stored = new List<long>();
            foreach (var message in messages)
            {
                var millis = new DateTimeOffset(message.Timestamp).ToUnixTimeMilliseconds();
                if (IncomingSmsHandler.Store(context, message.Address, message.Body, millis, message.SubId, read: !message.Unread) > 0)
                    stored.Add(message.Id);
            }

            if (stored.Count > 0)
                InvalidateSearchCaches();
            return stored;
        });

    public Task<IReadOnlyList<ReceivedSms>> GetReceivedMessagesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<ReceivedSms>>(() =>
        {
            var context = Platform.AppContext;
            var smsUri = Telephony.Sms.ContentUri;
            if (smsUri == null)
                return [];

            var contacts = LoadContacts(context);
            var list = new List<ReceivedSms>();
            using var cursor = context.ContentResolver?.Query(
                smsUri,
                [Telephony.Sms.InterfaceConsts.Id, Telephony.Sms.InterfaceConsts.ThreadId, Telephony.Sms.InterfaceConsts.Address,
                    Telephony.Sms.InterfaceConsts.Body, Telephony.Sms.InterfaceConsts.Date, Telephony.Sms.InterfaceConsts.Read, "sub_id"],
                $"{Telephony.Sms.InterfaceConsts.Type} = {(int)SmsMessageType.Inbox} AND {Telephony.Sms.InterfaceConsts.Locked} = 0",
                null,
                $"{Telephony.Sms.InterfaceConsts.Date} DESC");
            if (cursor == null)
                return list;

            var subCol = cursor.GetColumnIndex("sub_id");
            while (cursor.MoveToNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var address = cursor.GetString(2) ?? string.Empty;
                var fromContact = PhoneNumberNormalizer.ToContactKey(address) is { } key && contacts.ContainsKey(key);
                list.Add(new ReceivedSms(
                    cursor.GetLong(0),
                    cursor.GetLong(1),
                    address,
                    cursor.GetString(3) ?? string.Empty,
                    cursor.GetLong(4),
                    subCol >= 0 && !cursor.IsNull(subCol) ? cursor.GetInt(subCol) : 0,
                    Unread: cursor.GetInt(5) == 0,
                    fromContact));
            }

            return list;
        }, cancellationToken);

    public Task<IReadOnlyList<long>> RemoveReceivedAsync(IReadOnlyList<ReceivedSms> messages, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<long>>(async () =>
        {
            var context = Platform.AppContext;
            var smsUri = Telephony.Sms.ContentUri;
            var removed = new List<long>();
            if (smsUri == null || context.ContentResolver is not { } resolver)
                return removed;

            // The row must still be the one the user approved: an id the provider reused, or a message edited or locked
            // since the scan, is left alone.
            var where = $"{Telephony.Sms.InterfaceConsts.Id} = ? AND {Telephony.Sms.InterfaceConsts.Date} = ? " +
                        $"AND {Telephony.Sms.InterfaceConsts.Type} = {(int)SmsMessageType.Inbox} AND {Telephony.Sms.InterfaceConsts.Locked} = 0 " +
                        $"AND {Telephony.Sms.InterfaceConsts.Address} = ? AND {Telephony.Sms.InterfaceConsts.Body} = ? AND {Telephony.Sms.InterfaceConsts.Read} = ?";
            foreach (var message in messages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var args = new[] { message.Id.ToString(CultureInfo.InvariantCulture), message.DateMillis.ToString(CultureInfo.InvariantCulture), message.Address, message.Body, message.Unread ? "0" : "1" };
                    if (resolver.Delete(smsUri, where, args) > 0)
                        removed.Add(message.Id);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Removing a scanned message failed: {ex}");
                }
            }

            if (removed.Count > 0)
            {
                if (_metadataRepo != null)
                    await _metadataRepo.DeleteAsync(removed);
                InvalidateSearchCaches();
            }

            return removed;
        }, cancellationToken);

    /// <summary>A delivery report confirmed the message reached the phone.</summary>
    internal static void MarkDelivered(Context context, long rowId) =>
        ApplyReport(context, rowId, SmsStatusHelper.StatusComplete, delivered: true);

    /// <summary>A delivery report said the carrier gave up: the message never reached the phone.</summary>
    internal static void MarkDeliveryFailed(Context context, long rowId) =>
        ApplyReport(context, rowId, SmsStatusHelper.StatusFailed, delivered: false);

    private static void ApplyReport(Context context, long rowId, int status, bool delivered)
    {
        try
        {
            var smsUri = Telephony.Sms.ContentUri;
            if (smsUri == null)
                return;

            var values = new ContentValues();
            values.Put(Telephony.Sms.InterfaceConsts.Status, status);
            // Only a sent message not already settled the same way: a report that arrives twice (the carrier repeats
            // them) must neither notify twice nor undo a delivery.
            var column = Telephony.Sms.InterfaceConsts.Status;
            var unsettled = delivered
                ? $"({column} IS NULL OR {column} <> {SmsStatusHelper.StatusComplete})"
                : $"({column} IS NULL OR {column} NOT IN ({SmsStatusHelper.StatusComplete}, {SmsStatusHelper.StatusFailed}))";
            var updated = context.ContentResolver?.Update(smsUri, values,
                $"{Telephony.Sms.InterfaceConsts.Id} = ? AND {Telephony.Sms.InterfaceConsts.Type} = {(int)SmsMessageType.Sent} AND {unsettled}",
                [rowId.ToString()]) ?? 0;
            if (updated == 0)
                return;
        }
        catch (Exception)
        {
            return;
        }

        InvalidateSearchCaches();
        var threadId = ThreadIdOf(context, rowId);
        if (delivered)
            SmsSendTracker.RaiseDelivered(rowId, threadId);
        else
            SmsSendTracker.RaiseDeliveryFailed(rowId, threadId);

        DeliveryNotifier.Show(context, rowId, delivered);
    }

    private static void SetOutgoingPending(Context context, long rowId)
    {
        try
        {
            var smsUri = Telephony.Sms.ContentUri;
            if (smsUri == null)
                return;

            var values = new ContentValues();
            values.Put(Telephony.Sms.InterfaceConsts.Type, (int)SmsMessageType.Outbox);
            values.Put(Telephony.Sms.InterfaceConsts.Status, SmsStatusHelper.StatusPending);
            values.Put(Telephony.Sms.InterfaceConsts.ErrorCode, 0);
            SmsFailureStore.Clear(rowId);
            // Resent now; also keeps the retry from counting as unconfirmed straight away.
            values.Put(Telephony.Sms.InterfaceConsts.Date, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            context.ContentResolver?.Update(smsUri, values, $"{Telephony.Sms.InterfaceConsts.Id} = ?", [rowId.ToString()]);
        }
        catch (Exception)
        {
        }

        InvalidateSearchCaches();
    }

    private static IList<string>? DivideMessage(SmsManager? smsManager, string text)
    {
        if (smsManager == null)
            return null;

        try
        {
            return smsManager.DivideMessage(text);
        }
        catch (Java.Lang.SecurityException ex)
        {
            // For a long non-GSM text some builds check the carrier's EMS support through
            // TelephonyManager.getGroupIdLevel1, which needs READ_PHONE_STATE that this app does not hold.
            global::Android.Util.Log.Warn(SmsSendTracker.LogTag, $"DivideMessage refused, splitting here: {ex.Message}");
            return SmsSegmentCounter.Split(text);
        }
    }

    public Task<SmsSendResult> SendSmsAsync(string address, string text, int subId, long messageId = 0, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            // To a group everything goes through MmsOutbox.
            if (MmsRowId.IsMms(messageId) || GroupConversation.IsGroup(address))
                return SmsSendResult.Failed;

            var context = Platform.AppContext;
            SmsManager? smsManager = null;

#pragma warning disable CA1422
            if (subId > 0)
            {
                try
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(31))
                    {
                        var baseManager = context.GetSystemService(Java.Lang.Class.FromType(typeof(SmsManager))) as SmsManager;
                        smsManager = baseManager?.CreateForSubscriptionId(subId);
                    }
                    else
                    {
                        smsManager = SmsManager.GetSmsManagerForSubscriptionId(subId);
                    }
                }
                catch
                {
                    smsManager = SmsManager.Default;
                }
            }

            smsManager ??= SmsManager.Default;
#pragma warning restore CA1422

            // Store first: if the process dies mid-send the message is still in the history.
            if (messageId <= 0)
                messageId = InsertOutgoing(context, address, text, subId, finalOk: null);
            else
                SetOutgoingPending(context, messageId);
            InvalidateSearchCaches();

            Task<bool> outcome;
            try
            {
                var parts = DivideMessage(smsManager, text);
                outcome = smsManager == null
                    ? Task.FromResult(false)
                    : SmsSendTracker.SendAsync(smsManager, address, text, parts, context, messageId);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(SmsSendTracker.LogTag, $"Preparing the send failed for row {messageId}: {ex}");
                SmsFailureStore.Record(context, messageId, 0, $"Could not prepare the send: {ex.GetType().Name}: {ex.Message}");
                outcome = Task.FromResult(false);
            }

            // Runs whether or not the caller is still waiting, so a slow send that does go out
            // still turns the row into Sent (and a real failure into Failed).
            var rowId = messageId;
            _ = outcome.ContinueWith(t =>
            {
                var ok = t.Status == TaskStatus.RanToCompletion && t.Result;
                if (rowId > 0)
                {
                    UpdateOutgoingState(context, rowId, ok);
                }
                else
                {
                    // Could not be stored up front; record the outcome now.
                    InsertOutgoing(context, address, text, subId, ok);
                    InvalidateSearchCaches();
                }
            }, TaskScheduler.Default);

            var finished = await Task.WhenAny(outcome, Task.Delay(SendWaitLimit, cancellationToken)).ConfigureAwait(false);
            if (finished != outcome)
                return SmsSendResult.Pending;

            return outcome.Result ? SmsSendResult.Sent : SmsSendResult.Failed;
        }, cancellationToken);

    public Task<bool> MarkThreadAsReadAsync(long threadId, CancellationToken cancellationToken = default) =>
        Task.Run(() => MarkThreadRead(Platform.AppContext, threadId), cancellationToken);

    /// <summary>Marks the thread read and dismisses its notification. Also used by the notification's own "Mark as read".</summary>
    internal static bool MarkThreadRead(Context context, long threadId)
    {
        var smsUri = Telephony.Sms.ContentUri;
        if (smsUri == null)
            return false;

        try
        {
            var values = new ContentValues();
            values.Put(Telephony.Sms.InterfaceConsts.Read, 1);
            values.Put(Telephony.Sms.InterfaceConsts.Seen, 1);

            var rows = context.ContentResolver?.Update(
                smsUri,
                values,
                $"{Telephony.Sms.InterfaceConsts.ThreadId} = ? AND {Telephony.Sms.InterfaceConsts.Read} = 0",
                [threadId.ToString()]);

            var mmsRows = MmsStore.MarkRead(context, threadId);
            InvalidateSearchCaches();
            MessageNotifier.Cancel(context, threadId);
            return rows + mmsRows > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public Task<bool> MarkThreadAsUnreadAsync(long threadId, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var context = Platform.AppContext;
            var smsUri = Telephony.Sms.ContentUri;
            if (smsUri == null)
                return false;

            try
            {
                // Only the newest incoming message: flagging the whole thread would show a badge
                // of "every message in the chat" and put the unread divider at its very top.
                long newestInboxId = 0, newestDateMs = 0;
                using (var cursor = context.ContentResolver?.Query(
                    smsUri,
                    [Telephony.Sms.InterfaceConsts.Id, Telephony.Sms.InterfaceConsts.Date],
                    $"{Telephony.Sms.InterfaceConsts.ThreadId} = ? AND {Telephony.Sms.InterfaceConsts.Type} = {(int)SmsMessageType.Inbox}",
                    [threadId.ToString()],
                    "date DESC LIMIT 1"))
                {
                    if (cursor != null && cursor.MoveToFirst())
                    {
                        newestInboxId = cursor.GetLong(0);
                        newestDateMs = cursor.GetLong(1);
                    }
                }

                if (MmsStore.NewestReceived(context, threadId) is { } mms && (newestInboxId <= 0 || mms.DateMs >= newestDateMs))
                {
                    var marked = MmsStore.MarkUnread(context, mms.StoreId);
                    InvalidateSearchCaches();
                    return marked;
                }

                if (newestInboxId <= 0)
                    return false;

                var values = new ContentValues();
                values.Put(Telephony.Sms.InterfaceConsts.Read, 0);
                values.Put(Telephony.Sms.InterfaceConsts.Seen, 0);

                var rows = context.ContentResolver?.Update(
                    smsUri,
                    values,
                    $"{Telephony.Sms.InterfaceConsts.Id} = ?",
                    [newestInboxId.ToString()]);

                InvalidateSearchCaches();
                return (rows ?? 0) > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }, cancellationToken);

    public Task<bool> DeleteThreadsAsync(IReadOnlyList<long> threadIds, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            if (threadIds == null || threadIds.Count == 0)
                return false;

            var context = Platform.AppContext;
            var smsUri = Telephony.Sms.ContentUri;
            if (smsUri == null)
                return false;

            try
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // Not by the conversation's own URI, which would also delete an MMS that could not be kept, or arrived just
                // now. The SMS go last: with them the provider drops the conversations left empty.
                var stored = threadIds.Where(id => id > 0).ToList();
                var mms = await TrashMmsAsync(context, $"thread_id IN ({string.Join(",", stored)})", now);
                if (mms.Complete == true)
                    MmsStore.DeleteHidden(context, stored);

                var idStrings = threadIds.Select(id => id.ToString()).ToArray();
                var placeholders = string.Join(",", threadIds.Select(_ => "?"));
                await KeepInTrashAsync(context, $"{Telephony.Sms.InterfaceConsts.ThreadId} IN ({placeholders})", idStrings, now);
                var deleted = context.ContentResolver?.Delete(
                    smsUri,
                    $"{Telephony.Sms.InterfaceConsts.ThreadId} IN ({placeholders})",
                    idStrings) ?? 0;

                if (_metadataRepo != null)
                {
                    // An MMS that may still be there keeps its star.
                    await _metadataRepo.DeleteForThreadsAsync(threadIds, keepMms: mms.Complete != true);
                    await _metadataRepo.DeleteAsync(mms.Deleted);
                }

                // Not awaited: the rows are gone, and dismissing notifications is a service call the delete need not wait for.
                _ = Task.Run(() => MessageNotifier.CancelMany(context, threadIds));

                InvalidateSearchCaches();
                return deleted + mms.Deleted.Count > 0 && mms.Complete != false;
            }
            catch (Exception)
            {
                return false;
            }
        }, cancellationToken);

    /// <summary>
    /// Copies the rows about to be deleted into the trash. A failure to keep them does not stop the delete: the user asked
    /// for it, and the messages are on their way out either way.
    /// </summary>
    private static async Task KeepInTrashAsync(Context context, string where, string[] args, long now)
    {
        try
        {
            var trash = IPlatformApplication.Current?.Services.GetService<ITrashRepository>();
            var smsUri = Telephony.Sms.ContentUri;
            if (trash is null || smsUri is null)
                return;

            var kept = new List<TrashedMessage>();
            using (var cursor = context.ContentResolver?.Query(
                smsUri,
                [Telephony.Sms.InterfaceConsts.Address, Telephony.Sms.InterfaceConsts.Body, Telephony.Sms.InterfaceConsts.Date, Telephony.Sms.InterfaceConsts.Type, "sub_id"],
                where,
                args,
                null))
            {
                while (cursor is not null && cursor.MoveToNext())
                {
                    var type = cursor.GetInt(3);
                    if (type == SmsStatusHelper.TypeDraft)
                        continue;

                    kept.Add(new TrashedMessage(0, cursor.GetString(0) ?? string.Empty, cursor.GetString(1) ?? string.Empty,
                        cursor.GetLong(2), type, cursor.IsNull(4) ? -1 : cursor.GetInt(4), now));
                }
            }

            await trash.AddAsync(kept);
            await trash.DeleteOlderThanAsync(TrashPolicy.Cutoff(DateTime.Now));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Keeping the messages in the trash failed: {ex}");
        }
    }

    // Kept and deleted this many at a time: the files of a long conversation can take more room than the phone has twice.
    private const int TrashBatchSize = 50;

    /// <summary>
    /// Moves MMS to the trash. Unlike an SMS, one that cannot be kept is not deleted: nothing else has its attachments.
    /// Returns the ids that are gone, and whether those are all; null when the store cannot say whether there are any.
    /// </summary>
    private async Task<(List<long> Deleted, bool? Complete)> TrashMmsAsync(Context context, string where, long now)
    {
        var deleted = new List<long>();
        var complete = true;
        if (!MmsStore.HasAny(context))
            return (deleted, complete);

        List<SmsMessage> messages;
        try
        {
            messages = MmsStore.Read(context, where, CancellationToken.None);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading the MMS to delete failed: {ex}");
            return (deleted, null);
        }

        try
        {
            if (messages.Count == 0)
                return (deleted, complete);
            if (!IsDefaultSmsApp() || IPlatformApplication.Current?.Services.GetService<ITrashRepository>() is not { } trash)
                return (deleted, false);

            var folder = System.IO.Path.Combine(context.NoBackupFilesDir!.AbsolutePath, "mms", "trash");
            // One conversation is one entry in the trash, so everyone in a group goes under the same number.
            var addresses = new Dictionary<long, string>();
            foreach (var batch in messages.Chunk(TrashBatchSize))
            {
                var kept = new List<TrashedMessage>();
                var leaving = new List<long>();
                foreach (var message in batch)
                {
                    if (KeepMms(context, folder, message, addresses, now) is { } entry)
                    {
                        kept.Add(entry);
                        leaving.Add(message.Id);
                    }
                    else
                    {
                        complete = false;
                    }
                }

                if (!await trash.AddAsync(kept))
                {
                    kept.ForEach(entry => System.IO.File.Delete(entry.MmsFile!));
                    complete = false;
                    continue;
                }

                var gone = await DeleteKeptAsync(context, trash, kept, leaving);
                complete &= gone.Count == leaving.Count;
                deleted.AddRange(gone);
            }

            await trash.DeleteOlderThanAsync(TrashPolicy.Cutoff(DateTime.Now));
            DeleteOldTrashFiles(folder);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Moving MMS to the trash failed: {ex}");
            complete = false;
        }

        return (deleted, complete);
    }

    /// <summary>
    /// Deletes messages the trash holds now and returns those that are gone. One that is still in the store whole leaves the
    /// trash again: put back later, it would be there twice.
    /// </summary>
    /// <param name="kept">The entry of each of <paramref name="ids"/>.</param>
    private static async Task<List<long>> DeleteKeptAsync(Context context, ITrashRepository trash, List<TrashedMessage> kept, List<long> ids)
    {
        var storeIds = ids.ConvertAll(MmsRowId.ToStore);
        try
        {
            if (MmsStore.DeleteMany(context, storeIds) == ids.Count)
                return ids;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Deleting MMS failed: {ex.GetType().Name}");
        }

        var left = MmsStore.Existing(context, storeIds);
        var doubled = kept.Where((entry, i) => left.Contains(storeIds[i]) && IsWhole(context, storeIds[i], entry.MmsFile!)).Select(entry => entry.MmsFile).ToHashSet();
        if (doubled.Count > 0)
            await trash.DeleteAsync((await trash.GetAllAsync()).Where(entry => entry.MmsFile is not null && doubled.Contains(entry.MmsFile)).Select(entry => entry.Id));
        return ids.Where(id => !left.Contains(MmsRowId.ToStore(id))).ToList();
    }

    // The store deletes the files of a message before its row, and may fail in between: then the trash has the only copy.
    private static bool IsWhole(Context context, long storeId, string file) =>
        MmsStore.ReadArchived(context, storeId) is { } inStore && MmsArchive.Read(file) is { } inTrash
        && inStore.Parts.Select(p => p.Data.Length).SequenceEqual(inTrash.Parts.Select(p => p.Data.Length));

    private static TrashedMessage? KeepMms(Context context, string folder, SmsMessage message, Dictionary<long, string> addresses, long now)
    {
        try
        {
            if (MmsStore.ReadArchived(context, MmsRowId.ToStore(message.Id)) is not { } archived)
                return null;

            if (!addresses.TryGetValue(message.ThreadId, out var address))
                addresses[message.ThreadId] = address = ReadGroup(context, message.ThreadId, out _) ?? archived.Sender ?? archived.Recipients.FirstOrDefault() ?? string.Empty;

            var file = System.IO.Path.Combine(folder, $"{Guid.NewGuid():N}.mms");
            MmsArchive.Write(file, archived);
            // With words where it has no text: they are what the trash lists, and all that comes back without the file.
            return new TrashedMessage(0, address, MmsStore.PreviewOf(message), MmsStore.DateMsOf(message), archived.Box, message.SubId, now, file);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Keeping an MMS in the trash failed: {ex.GetType().Name}");
            return null;
        }
    }

    // Emptied by an older version of the app, which does not know about the files, the trash leaves them behind.
    private static void DeleteOldTrashFiles(string folder)
    {
        try
        {
            if (!System.IO.Directory.Exists(folder))
                return;

            var cutoff = TrashPolicy.Cutoff(DateTime.UtcNow);
            foreach (var file in System.IO.Directory.EnumerateFiles(folder).Where(f => System.IO.File.GetLastWriteTimeUtc(f) < cutoff))
                System.IO.File.Delete(file);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Deleting old trash files failed: {ex.GetType().Name}");
        }
    }

    // The provider recomputes the conversation for every row it takes. Restored in small batches, with a breath between,
    // it stays free for the chat that is being opened meanwhile.
    private const int RestoreBatchSize = 50;

    public Task<int> RestoreMessagesAsync(IReadOnlyList<TrashedMessage> messages) =>
        Task.Run(async () =>
        {
            var mmsThreads = new List<long>();
            var asSms = messages.Any(m => m.MmsFile is not null) ? await RestoreMmsAsync(messages, mmsThreads) : messages;
            var threads = RestoreThreads(Platform.AppContext, TrashPolicy.ConversationAddresses(asSms));
            var restored = await InsertRestoredAsync(asSms, threads, m => RestoredRow(m.Address, m.Body, m.DateMs, m.Type, read: true, m.SubId));
            // An MMS that did not come back keeps the whole entry in the trash; tried again, these would come twice.
            if (asSms.Count < messages.Count && restored == asSms.Count)
                await ForgetTrashedAsync(asSms.Select(m => m.Id));

            restored += mmsThreads.Count;
            if (restored > 0)
            {
                var touched = threads.Values.Concat(mmsThreads).Distinct().ToList();
                // The inbox and an open chat read the store again.
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    foreach (var threadId in touched)
                        Gheychi.App.Platforms.Android.Receivers.SmsDeliverReceiver.RaiseSmsReceived(threadId);
                });
            }

            return restored;
        });

    /// <summary>
    /// Puts back the MMS among <paramref name="messages"/> and adds the conversation of each to <paramref name="threads"/>.
    /// Returns the rest, to be put back as SMS: with them the MMS whose file is gone (a phone's backup leaves it out), of
    /// which the text is left.
    /// </summary>
    private static async Task<List<TrashedMessage>> RestoreMmsAsync(IReadOnlyList<TrashedMessage> messages, List<long> threads)
    {
        var context = Platform.AppContext;
        var asSms = new List<TrashedMessage>();
        var threadOf = new Dictionary<string, long>();
        foreach (var message in messages)
        {
            if (message.MmsFile is not { } file || !System.IO.File.Exists(file))
            {
                // A group's text has no one number to come back under, and stays readable in the trash.
                if (message.MmsFile is null || !message.Address.Contains(';'))
                    asSms.Add(message);
                continue;
            }

            try
            {
                if (MmsArchive.Read(file) is not { } archived)
                    continue;

                // One person's messages go to one conversation, as their SMS do: see RestoreThreads.
                long threadId = 0;
                IReadOnlyList<string> people = archived.Sender is { } sender ? [sender, .. archived.Recipients] : archived.Recipients;
                if (people is [var person])
                {
                    var key = PhoneNumberNormalizer.ToLookupKey(person);
                    if (!threadOf.TryGetValue(key, out threadId))
                        threadOf[key] = threadId = RestoreThreads(context, new Dictionary<string, string> { [key] = person }).GetValueOrDefault(key);
                }

                var storeId = MmsStore.InsertArchived(context, archived with { Read = true }, threadId);
                if (storeId <= 0)
                    continue;

                await ForgetTrashedAsync([message.Id]);
                threads.Add(MmsStore.ThreadOf(context, storeId));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Restoring an MMS failed: {ex}");
            }
        }

        if (threads.Count > 0)
            InvalidateSearchCaches();
        return asSms;
    }

    private static Task ForgetTrashedAsync(IEnumerable<long> ids) =>
        IPlatformApplication.Current?.Services.GetService<ITrashRepository>() is { } trash ? trash.DeleteAsync(ids) : Task.CompletedTask;

    public Task<IReadOnlyList<StoredSms>> GetAllMessagesAsync() =>
        Task.Run<IReadOnlyList<StoredSms>>(() =>
        {
            var list = new List<StoredSms>();
            using var cursor = Telephony.Sms.ContentUri is not { } smsUri ? null : Platform.AppContext.ContentResolver?.Query(
                smsUri,
                [Telephony.Sms.InterfaceConsts.Id, Telephony.Sms.InterfaceConsts.ThreadId, Telephony.Sms.InterfaceConsts.Address,
                    Telephony.Sms.InterfaceConsts.Body, Telephony.Sms.InterfaceConsts.Date, Telephony.Sms.InterfaceConsts.Type,
                    Telephony.Sms.InterfaceConsts.Read, Telephony.Sms.InterfaceConsts.Status],
                null,
                null,
                $"{Telephony.Sms.InterfaceConsts.Date} DESC");
            if (cursor is null)
                throw new InvalidOperationException("The SMS store gave no answer.");

            while (cursor.MoveToNext())
            {
                list.Add(new StoredSms(cursor.GetLong(0), cursor.GetLong(1), new BackupMessage(
                    cursor.GetString(2) ?? string.Empty,
                    cursor.GetString(3) ?? string.Empty,
                    cursor.GetLong(4),
                    cursor.GetInt(5),
                    Read: cursor.GetInt(6) != 0,
                    cursor.IsNull(7) ? SmsStatusHelper.StatusNone : cursor.GetInt(7))));
            }

            return list;
        });

    public Task<int> RestoreBackupAsync(IReadOnlyList<BackupMessage> messages, Action<int> progress) =>
        Task.Run(async () =>
        {
            var threads = RestoreThreads(Platform.AppContext, BackupMerge.ConversationAddresses(messages));
            return await InsertRestoredAsync(messages, threads, m =>
            {
                var row = RestoredRow(m.Address, m.Body, m.DateMs, m.Type, m.Read, subId: 0);
                if (m.Type == SmsStatusHelper.TypeSent)
                    row.Put(Telephony.Sms.InterfaceConsts.Status, m.Status);
                return row;
            }, progress);
        });

    public Task<IReadOnlyDictionary<string, long>> FindThreadsAsync(IEnumerable<string> addresses) =>
        Task.Run<IReadOnlyDictionary<string, long>>(() => RestoreThreads(
            Platform.AppContext,
            addresses.GroupBy(PhoneNumberNormalizer.ToLookupKey).ToDictionary(g => g.Key, g => g.First())));

    private static ContentValues RestoredRow(string address, string body, long dateMs, int savedType, bool read, int subId)
    {
        var type = TrashPolicy.RestoredType(savedType);
        var values = new ContentValues();
        values.Put(Telephony.Sms.InterfaceConsts.Address, address);
        values.Put(Telephony.Sms.InterfaceConsts.Body, body);
        values.Put(Telephony.Sms.InterfaceConsts.Date, dateMs);
        values.Put(Telephony.Sms.InterfaceConsts.Read, read ? 1 : 0);
        values.Put(Telephony.Sms.InterfaceConsts.Type, type);
        if (type == SmsStatusHelper.TypeFailed)
            values.Put(Telephony.Sms.InterfaceConsts.Status, SmsStatusHelper.StatusFailed);
        if (subId > 0)
            values.Put("sub_id", subId);
        return values;
    }

    /// <summary>Stops at the first batch the store refuses; returns how many messages went in before it.</summary>
    private static async Task<int> InsertRestoredAsync<T>(
        IReadOnlyList<T> messages, Dictionary<string, long> threads, Func<T, ContentValues> toRow, Action<int>? progress = null)
    {
        if (Telephony.Sms.ContentUri is not { } smsUri || Platform.AppContext.ContentResolver is not { } resolver)
            return 0;

        var restored = 0;
        try
        {
            foreach (var batch in messages.Chunk(RestoreBatchSize))
            {
                // Built and freed batch by batch: Android ends an app that holds about 50,000 Java objects at once.
                var rows = Array.ConvertAll(batch, m => toRow(m));
                try
                {
                    foreach (var row in rows)
                    {
                        if (threads.TryGetValue(PhoneNumberNormalizer.ToLookupKey(row.GetAsString(Telephony.Sms.InterfaceConsts.Address) ?? string.Empty), out var threadId))
                            row.Put(Telephony.Sms.InterfaceConsts.ThreadId, threadId);
                    }

                    restored += resolver.BulkInsert(smsUri, rows);
                }
                finally
                {
                    foreach (var row in rows)
                        row.Dispose();
                }

                progress?.Invoke(restored);
                if (restored < messages.Count)
                    await Task.Delay(20);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Restoring messages failed: {ex}");
        }

        if (restored > 0)
            InvalidateSearchCaches();
        return restored;
    }

    /// <summary>
    /// The thread each restored conversation goes back into, by lookup key: the chat still open for that number if there
    /// is one, else a thread for the number as the other side writes it. Pinned like a sent message is (see
    /// InsertOutgoing): left to the provider, a chat's sent and received messages, whose numbers are often written
    /// differently, came back as two threads, and the chat showed only one side while search found the rest.
    /// </summary>
    private static Dictionary<string, long> RestoreThreads(Context context, IReadOnlyDictionary<string, string> addresses)
    {
        var open = ThreadsByLookupKey(context);
        var threads = new Dictionary<string, long>();
        foreach (var (key, address) in addresses)
        {
            if (key.Length == 0)
                continue;

            try
            {
                var threadId = open.TryGetValue(key, out var found) ? found : GetOrCreateThreadId(context, address);
                if (threadId > 0)
                    threads[key] = threadId;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Finding the thread to restore into failed: {ex}");
            }
        }

        return threads;
    }

    // Single-recipient threads only: a group chat is never one number's conversation.
    private static Dictionary<string, long> ThreadsByLookupKey(Context context)
    {
        var byKey = new Dictionary<string, long>();
        var canonical = LoadCanonicalAddresses(context);
        try
        {
            var uri = global::Android.Net.Uri.Parse("content://mms-sms/conversations?simple=true");
            using var cursor = uri == null ? null : context.ContentResolver?.Query(uri, ["_id", "recipient_ids"], null, null, "date DESC");
            while (cursor is not null && cursor.MoveToNext())
            {
                var recipients = cursor.GetString(1)?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (recipients is { Length: 1 } && long.TryParse(recipients[0], out var recipient) &&
                    canonical.TryGetValue(recipient, out var address))
                    byKey.TryAdd(PhoneNumberNormalizer.ToLookupKey(address), cursor.GetLong(0));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading the threads failed: {ex}");
        }

        return byKey;
    }

    public Task<bool> DeleteMessagesAsync(IReadOnlyList<long> messageIds, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            if (messageIds == null || messageIds.Count == 0)
                return false;

            var context = Platform.AppContext;
            var smsUri = Telephony.Sms.ContentUri;
            if (smsUri == null)
                return false;

            try
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var mmsDeleted = new List<long>();
                bool? mmsComplete = true;
                if (messageIds.Any(MmsRowId.IsMms))
                {
                    var storeIds = string.Join(",", messageIds.Where(MmsRowId.IsMms).Select(MmsRowId.ToStore));
                    (mmsDeleted, mmsComplete) = await TrashMmsAsync(context, $"_id IN ({storeIds})", now);
                    messageIds = messageIds.Where(id => !MmsRowId.IsMms(id)).ToList();
                }

                var deleted = mmsDeleted.Count;
                if (messageIds.Count > 0)
                {
                    var idStrings = messageIds.Select(id => id.ToString()).ToArray();
                    var placeholders = string.Join(",", messageIds.Select(_ => "?"));
                    await KeepInTrashAsync(context, $"{Telephony.Sms.InterfaceConsts.Id} IN ({placeholders})", idStrings, now);
                    deleted += context.ContentResolver?.Delete(
                        smsUri,
                        $"{Telephony.Sms.InterfaceConsts.Id} IN ({placeholders})",
                        idStrings) ?? 0;
                }

                if (_metadataRepo != null)
                {
                    await _metadataRepo.DeleteAsync(messageIds.Concat(mmsDeleted));
                }

                InvalidateSearchCaches();
                return deleted > 0 && mmsComplete == true;
            }
            catch (Exception)
            {
                return false;
            }
        }, cancellationToken);

    private static IReadOnlyList<SimCardInfo>? _cachedSimList;
    private static IReadOnlyDictionary<int, int>? _cachedSimSlotMap;
    private static IReadOnlyDictionary<int, string>? _cachedSimCarrierMap;
    private static bool? _cachedIsDualSim;
    private static readonly object SimLock = new();

    private static string? GetSystemProperty(string key)
    {
        try
        {
            var process = Java.Lang.Runtime.GetRuntime()?.Exec(["/system/bin/getprop", key]);
            if (process != null)
            {
                using var reader = new System.IO.StreamReader(process.InputStream!);
                var line = reader.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(line))
                    return line;
            }
        }
        catch
        {
        }
        return null;
    }

    // 1-based slot -> subscription id of the SIM in it. Needs no permission, but only exists on Android 10+.
    private static Dictionary<int, int> ActiveSubscriptionsBySlot(Context context, int slotCount)
    {
        var bySlot = new Dictionary<int, int>();
        if (!OperatingSystem.IsAndroidVersionAtLeast(29) ||
            context.GetSystemService(Context.TelephonySubscriptionService) is not SubscriptionManager manager)
            return bySlot;

        for (var slot = 0; slot < slotCount; slot++)
        {
            try
            {
#pragma warning disable CA1422
                if (manager.GetSubscriptionIds(slot) is { Length: > 0 } ids && ids[0] > 0)
                    bySlot[slot + 1] = ids[0];
#pragma warning restore CA1422
            }
            catch
            {
            }
        }

        return bySlot;
    }

    private static readonly object SimDiscoveryLock = new();
    private static Java.Lang.Reflect.Method? _hiddenSlotLookup;
    private static bool _hiddenSlotLookupMissing;

    /// <summary>Forgets the SIMs found so the next request asks the phone again, after a SIM is inserted, removed or switched.</summary>
    public static void InvalidateSimInfo()
    {
        lock (SimLock)
        {
            _cachedSimList = null;
            _cachedSimSlotMap = null;
            _cachedSimCarrierMap = null;
            _cachedIsDualSim = null;
        }
    }

    private static int? SlotIndexOf(int subId)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                return global::Android.Telephony.SubscriptionManager.GetSlotIndex(subId);

            if (_hiddenSlotLookupMissing)
                return null;
            try
            {
                // Public only from Android 10, but there since 7 (as getSlotId before 8), needing no permission.
                _hiddenSlotLookup ??= Java.Lang.Class.FromType(typeof(global::Android.Telephony.SubscriptionManager))
                    .GetMethod(OperatingSystem.IsAndroidVersionAtLeast(26) ? "getSlotIndex" : "getSlotId", Java.Lang.Integer.Type!);
            }
            catch
            {
                _hiddenSlotLookupMissing = true;
                return null;
            }

            using var arg = Java.Lang.Integer.ValueOf(subId);
            using var index = _hiddenSlotLookup.Invoke(null, arg) as Java.Lang.Integer;
            return index?.IntValue();
        }
        catch
        {
            return null;
        }
    }

    private static bool HasSimInfo()
    {
        lock (SimLock)
            return _cachedSimList != null && _cachedSimSlotMap != null && _cachedSimCarrierMap != null && _cachedIsDualSim.HasValue;
    }

    private static void EnsureSimInfoInternal()
    {
        if (HasSimInfo())
            return;

        // One discovery at a time: before Android 10 it can ask the phone about hundreds of ids.
        lock (SimDiscoveryLock)
        {
            if (!HasSimInfo())
                DiscoverSims();
        }
    }

    private static void DiscoverSims()
    {
        var context = Platform.AppContext;

        var simOperators = GetSystemProperty("gsm.sim.operator.alpha");
        if (string.IsNullOrWhiteSpace(simOperators))
            simOperators = GetSystemProperty("gsm.operator.alpha");
        var operatorNames = !string.IsNullOrWhiteSpace(simOperators)
            ? simOperators.Split(',', StringSplitOptions.TrimEntries)
            : Array.Empty<string>();

        var telephony = context.GetSystemService(Context.TelephonyService) as TelephonyManager;
#pragma warning disable CA1422
        var phoneCount = OperatingSystem.IsAndroidVersionAtLeast(30)
            ? telephony?.ActiveModemCount ?? 1
            : telephony?.PhoneCount ?? 1;
#pragma warning restore CA1422

        var historySubIds = new HashSet<int>();
        try
        {
            if (Telephony.Sms.ContentUri is { } smsUri)
            {
                using var cursor = context.ContentResolver?.Query(smsUri, ["sub_id"], "sub_id > 0", null, "date DESC LIMIT 100");
                if (cursor != null)
                {
                    var col = cursor.GetColumnIndex("sub_id");
                    while (cursor.MoveToNext())
                        historySubIds.Add(cursor.GetInt(col));
                }
            }
        }
        catch
        {
        }

        var defaultSubIds = new HashSet<int>();
        foreach (var read in new Func<int>[]
                 {
                     () => global::Android.Telephony.SubscriptionManager.DefaultSmsSubscriptionId,
                     () => global::Android.Telephony.SubscriptionManager.DefaultSubscriptionId,
                     () => global::Android.Telephony.SubscriptionManager.DefaultVoiceSubscriptionId,
                     () => global::Android.Telephony.SubscriptionManager.DefaultDataSubscriptionId,
                 })
        {
            try
            {
                defaultSubIds.Add(read());
            }
            catch
            {
            }
        }

        var result = SimDiscovery.Discover(new SimFacts(
            PhoneCount: phoneCount,
            OperatorNames: operatorNames,
            MultiSimConfig: GetSystemProperty("persist.radio.multisim.config") is "dsds" or "dsda" or "tsts",
            HistorySubIds: historySubIds,
            DefaultSubIds: defaultSubIds,
            // Guessing subscriptions from SMS history and ids 1/2 can point a slot at a removed SIM's subscription, and
            // SmsManager then quietly sends from the default SIM: the system's own slot -> subscription mapping wins.
            ActiveSubBySlot: ActiveSubscriptionsBySlot(context, phoneCount),
            SlotIndexOf: SlotIndexOf,
            CarrierOf: subId =>
            {
                try
                {
                    var pinned = telephony?.CreateForSubscriptionId(subId);
                    var carrier = pinned?.SimOperatorName;
                    return string.IsNullOrWhiteSpace(carrier) ? pinned?.NetworkOperatorName : carrier;
                }
                catch
                {
                    return null;
                }
            }));

        lock (SimLock)
        {
            _cachedIsDualSim = result.IsDualSim;
            _cachedSimList = result.Sims;
            _cachedSimSlotMap = result.SlotBySub;
            _cachedSimCarrierMap = result.CarrierBySub;
        }
    }

    public Task<IReadOnlyList<SimCardInfo>> GetActiveSimsAsync()
    {
        lock (SimLock)
        {
            if (_cachedSimList != null)
                return Task.FromResult(_cachedSimList);
        }

        return Task.Run(() =>
        {
            EnsureSimInfoInternal();
            return _cachedSimList ?? (IReadOnlyList<SimCardInfo>)Array.Empty<SimCardInfo>();
        });
    }

    public Task<IReadOnlyList<FrequentContact>> GetFrequentContactsAsync(IReadOnlyDictionary<string, long> removedAt, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<FrequentContact>>(() =>
        {
            var context = Platform.AppContext;
            var contactMap = LoadContacts(context);
            if (contactMap.Count == 0 || Telephony.Sms.ContentUri is not { } smsUri)
                return [];

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sent = new List<SentSms>();
            try
            {
                // A text another app sent to a group has a row for each member, all of them in the group's conversation.
                var groups = ReadGroups(context, out _);
                using var cursor = context.ContentResolver?.Query(
                    smsUri,
                    [Telephony.Sms.InterfaceConsts.ThreadId, Telephony.Sms.InterfaceConsts.Address, Telephony.Sms.InterfaceConsts.Date],
                    $"{Telephony.Sms.InterfaceConsts.Type} = {SmsStatusHelper.TypeSent} AND {Telephony.Sms.InterfaceConsts.Date} > ?",
                    [(now - FrequentContacts.WindowMs).ToString(CultureInfo.InvariantCulture)],
                    null);
                while (cursor?.MoveToNext() == true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var address = cursor.GetString(1) ?? string.Empty;
                    var key = PhoneNumberNormalizer.ToLookupKey(address);
                    if (key.Length > 0 && !groups.ContainsKey(cursor.GetLong(0)) && contactMap.TryGetValue(key, out var name))
                        sent.Add(new SentSms(key, cursor.GetLong(0), address, name, cursor.GetLong(2)));
                }
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Reading frequent contacts failed: {ex}");
                return [];
            }

            return FrequentContacts.Rank(sent, removedAt, now);
        }, cancellationToken);

    public Task<IReadOnlyList<ContactEntry>> GetContactsAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<ContactEntry>>(() => LoadContactEntries(Platform.AppContext, cancellationToken), cancellationToken);

    private static List<ContactEntry> LoadContactEntries(Context context, CancellationToken cancellationToken)
    {
        var entries = new List<ContactEntry>();
        if (ContextCompat.CheckSelfPermission(context, Manifest.Permission.ReadContacts) != Permission.Granted)
            return entries;

        var uri = ContactsContract.CommonDataKinds.Phone.ContentUri;
        if (uri == null)
            return entries;

        try
        {
            using var cursor = context.ContentResolver?.Query(
                uri,
                [
                    ContactsContract.IContactsColumns.DisplayName,
                    ContactsContract.CommonDataKinds.Phone.Number,
                    "data2",
                    "data3"
                ],
                null,
                null,
                null);

            if (cursor == null)
                return entries;

            var nameCol = cursor.GetColumnIndex(ContactsContract.IContactsColumns.DisplayName);
            var numCol = cursor.GetColumnIndex(ContactsContract.CommonDataKinds.Phone.Number);
            var typeCol = cursor.GetColumnIndex("data2");
            var labelCol = cursor.GetColumnIndex("data3");
            var loc = Gheychi.App.Localization.LocalizationManager.Instance;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            while (cursor.MoveToNext())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var name = nameCol >= 0 ? cursor.GetString(nameCol) : null;
                // What stands after a pause or a wait sign is dialled in a call, and is no part of the number.
                var number = numCol >= 0 ? cursor.GetString(numCol)?.Split(',', ';')[0] : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(number))
                    continue;

                // The same number is often stored twice (SIM + account copies of one contact).
                if (!seen.Add(name + "|" + PhoneNumberNormalizer.ToLookupKey(number)))
                    continue;

                var type = typeCol >= 0 && !cursor.IsNull(typeCol) ? cursor.GetInt(typeCol) : 7;
                var custom = labelCol >= 0 ? cursor.GetString(labelCol) : null;
                var label = type switch
                {
                    1 => loc["Contact_Home"],
                    2 => loc["Contact_Mobile"],
                    3 => loc["Contact_Work"],
                    0 when !string.IsNullOrWhiteSpace(custom) => custom,
                    _ => loc["Contact_Other"]
                };

                entries.Add(new ContactEntry(name.Trim(), number.Trim(), label));
            }
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // A provider failure shows as an empty list rather than a crash.
        }

        return entries;
    }

    public Task<string?> FindContactNameAsync(string number) =>
        Task.Run(() => PhoneNumberNormalizer.ToContactKey(number) is { } key &&
                       LoadContacts(Platform.AppContext).TryGetValue(key, out var name) ? name : null);

    public Task<long> GetOrCreateThreadIdAsync(string address) =>
        Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(address))
                return 0L;

            try
            {
                return GetOrCreateThreadId(Platform.AppContext, address);
            }
            catch (Exception)
            {
                return 0L;
            }
        });

    public Task<bool> IsDualSimAsync()
    {
        lock (SimLock)
        {
            if (_cachedIsDualSim.HasValue)
                return Task.FromResult(_cachedIsDualSim.Value);
        }

        return Task.Run(() =>
        {
            EnsureSimInfoInternal();
            return _cachedIsDualSim ?? false;
        });
    }

    public Task<IReadOnlyDictionary<int, int>> GetSimSlotMapAsync()
    {
        lock (SimLock)
        {
            if (_cachedSimSlotMap != null)
                return Task.FromResult(_cachedSimSlotMap);
        }

        return Task.Run(() =>
        {
            EnsureSimInfoInternal();
            return _cachedSimSlotMap ?? (IReadOnlyDictionary<int, int>)new Dictionary<int, int>();
        });
    }

    public Task<IReadOnlyDictionary<int, string>> GetSimCarrierMapAsync()
    {
        lock (SimLock)
        {
            if (_cachedSimCarrierMap != null)
                return Task.FromResult(_cachedSimCarrierMap);
        }

        return Task.Run(() =>
        {
            EnsureSimInfoInternal();
            return _cachedSimCarrierMap ?? (IReadOnlyDictionary<int, string>)new Dictionary<int, string>();
        });
    }

    private static readonly object CanonicalAddressesLock = new();
    private static Dictionary<long, string>? _cachedCanonicalAddresses;
    private static long _lastCanonicalAddressesTick;

    private static Dictionary<long, string> LoadCanonicalAddresses(Context context)
    {
        lock (CanonicalAddressesLock)
        {
            var now = System.Environment.TickCount64;
            if (_cachedCanonicalAddresses != null && now - _lastCanonicalAddressesTick < 60000)
                return _cachedCanonicalAddresses;
        }

        var map = new Dictionary<long, string>();
        try
        {
            var uri = global::Android.Net.Uri.Parse("content://mms-sms/canonical-addresses");
            if (uri != null)
            {
                using var cursor = context.ContentResolver?.Query(uri, ["_id", "address"], null, null, null);
                if (cursor != null)
                {
                    var idCol = cursor.GetColumnIndex("_id");
                    var addrCol = cursor.GetColumnIndex("address");
                    while (cursor.MoveToNext())
                    {
                        if (idCol >= 0 && addrCol >= 0)
                        {
                            var id = cursor.GetLong(idCol);
                            var addr = cursor.GetString(addrCol);
                            if (!string.IsNullOrEmpty(addr))
                                map[id] = addr;
                        }
                    }
                }
            }
        }
        catch { }

        lock (CanonicalAddressesLock)
        {
            _cachedCanonicalAddresses = map;
            _lastCanonicalAddressesTick = System.Environment.TickCount64;
        }

        return map;
    }

    // ---- Groups ---------------------------------------------------------------------------------

    /// <summary>Everyone in the conversation, see <see cref="GroupConversation"/>; null when it is with one person.</summary>
    /// <param name="isRead">False when the phone did not say who is in it: null does not mean one person then.</param>
    internal static string? ReadGroup(Context context, long threadId, out bool isRead) =>
        ReadGroups(context, out isRead, threadId).GetValueOrDefault(threadId);

    /// <summary>The oldest conversation with just these people, the phone's own number aside; 0 when there is none.</summary>
    internal static long FindGroup(Context context, IReadOnlyCollection<string> people) =>
        ReadGroups(context, out _).Where(g => GroupConversation.HasSamePeople(GroupConversation.People(g.Value), people))
            .Select(g => g.Key).DefaultIfEmpty().Min();

    /// <param name="threadId">Null for all conversations.</param>
    private static Dictionary<long, string> ReadGroups(Context context, out bool isRead, long? threadId = null)
    {
        isRead = false;
        var groups = new Dictionary<long, string>();
        try
        {
            var uri = global::Android.Net.Uri.Parse("content://mms-sms/conversations?simple=true");
            using var cursor = uri == null ? null : context.ContentResolver?.Query(
                uri, ["_id", "recipient_ids"], threadId is { } id ? $"_id = {id}" : null, null, null);
            IReadOnlyCollection<string>? ownNumbers = null;
            while (cursor is not null && cursor.MoveToNext())
            {
                var recipients = cursor.GetString(1);
                isRead |= !string.IsNullOrWhiteSpace(recipients);
                if (recipients?.Trim().Contains(' ') != true)
                    continue;

                var address = AddressOf(context, recipients, LoadCanonicalAddresses(context), ref ownNumbers);
                // Also with a member nobody knows: it is not to be taken for a conversation with one of the others.
                if (address.Contains(';'))
                    groups[cursor.GetLong(0)] = address;
            }
        }
        catch (Exception ex)
        {
            isRead = false;
            System.Diagnostics.Debug.WriteLine($"Reading the groups failed: {ex}");
        }

        return groups;
    }

    /// <param name="recipientIds">As the threads table has them: "12 31 7".</param>
    /// <param name="ownNumbers">Asked for once, and only when there is a group.</param>
    private static string AddressOf(
        Context context, string? recipientIds, Dictionary<long, string> canonicalAddresses, ref IReadOnlyCollection<string>? ownNumbers)
    {
        var ids = (recipientIds ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(id => long.TryParse(id, out var number) ? number : -1).ToList();
        if (ids.Count <= 1)
            return ids.Count == 1 ? canonicalAddresses.GetValueOrDefault(ids[0]) ?? string.Empty : string.Empty;

        if (!ids.TrueForAll(canonicalAddresses.ContainsKey))
        {
            // Kept from before one of them was first written to.
            lock (CanonicalAddressesLock)
                _cachedCanonicalAddresses = null;
            canonicalAddresses = LoadCanonicalAddresses(context);
        }

        ownNumbers ??= MmsSims.OwnNumbers(context);
        // With a name in place of a number the conversation cannot be answered: nobody may be left out without a word.
        return GroupConversation.AddressOf(ids.ConvertAll(id => canonicalAddresses.GetValueOrDefault(id) ?? MmsConversation.UnknownSender), ownNumbers);
    }

    private static string? NameOf(string address, Dictionary<string, string> contactMap)
    {
        string? Saved(string number) => contactMap.GetValueOrDefault(PhoneNumberNormalizer.ToLookupKey(number));
        return GroupConversation.IsGroup(address) ? GroupConversation.KnownTitle(address, Saved)
            : Saved(address) ?? (PhoneNumberNormalizer.IsAlphanumeric(address) ? address : null);
    }

    private static long GetOrCreateThreadId(Context context, string address) =>
        GroupConversation.IsGroup(address)
            ? Telephony.Threads.GetOrCreateThreadId(context, GroupConversation.People(address).ToList())
            : Telephony.Threads.GetOrCreateThreadId(context, address);

    private static readonly object ContactsLock = new();
    private static Dictionary<string, string>? _cachedContactMap;
    private static long _lastContactsLoadTick;
    private static ContactsObserver? _contactsObserver;
    // Bumped by every change to the contacts; the cached map is good while it was read at the current one.
    private static int _contactsVersion;
    private static int _cachedContactsVersion;

    /// <summary>Raised on the main thread when the phone's contacts changed, once a burst of edits (a sync) settles.</summary>
    public static event Action? ContactsChanged;

    private static Dictionary<string, string> LoadContacts(Context context)
    {
        lock (ContactsLock)
        {
            // Watched: kept until a contact changes. Not watched (registering failed): read again after a minute.
            var fresh = _contactsObserver != null
                ? _cachedContactsVersion == Volatile.Read(ref _contactsVersion)
                : System.Environment.TickCount64 - _lastContactsLoadTick < 60000;
            if (_cachedContactMap != null && fresh)
                return _cachedContactMap;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (ContextCompat.CheckSelfPermission(context, Manifest.Permission.ReadContacts) != Permission.Granted)
            return map;

        WatchContacts(context);
        var version = Volatile.Read(ref _contactsVersion);

        var contactsUri = ContactsContract.CommonDataKinds.Phone.ContentUri;
        if (contactsUri == null)
            return map;

        try
        {
            using var cursor = context.ContentResolver?.Query(
                contactsUri,
                [
                    ContactsContract.CommonDataKinds.Phone.Number,
                    ContactsContract.IContactsColumns.DisplayName
                ],
                null,
                null,
                null);

            if (cursor == null)
                return map;

            var numCol = cursor.GetColumnIndex(ContactsContract.CommonDataKinds.Phone.Number);
            var nameCol = cursor.GetColumnIndex(ContactsContract.IContactsColumns.DisplayName);

            while (cursor.MoveToNext())
            {
                var rawNum = numCol >= 0 ? cursor.GetString(numCol) : null;
                var name = nameCol >= 0 ? cursor.GetString(nameCol) : null;
                if (!string.IsNullOrEmpty(rawNum) && !string.IsNullOrEmpty(name))
                {
                    var key = PhoneNumberNormalizer.ToLookupKey(rawNum);
                    map.TryAdd(key, name);
                }
            }
        }
        catch (Exception)
        {
            return map;
        }

        lock (ContactsLock)
        {
            _cachedContactMap = map;
            _cachedContactsVersion = version;
            _lastContactsLoadTick = System.Environment.TickCount64;
        }

        return map;
    }

    private static void WatchContacts(Context context)
    {
        lock (ContactsLock)
        {
            if (_contactsObserver != null || context.ContentResolver is not { } resolver || ContactsContract.Contacts.ContentUri is not { } uri)
                return;

            try
            {
                var observer = new ContactsObserver(new Handler(Looper.MainLooper!));
                resolver.RegisterContentObserver(uri, true, observer);
                _contactsObserver = observer;
            }
            catch (Java.Lang.SecurityException)
            {
            }
        }
    }

    private sealed class ContactsObserver : ContentObserver
    {
        private readonly Handler _handler;
        private readonly Java.Lang.Runnable _raise = new(() => ContactsChanged?.Invoke());

        public ContactsObserver(Handler handler) : base(handler) => _handler = handler;

        public override void OnChange(bool selfChange)
        {
            Interlocked.Increment(ref _contactsVersion);
            // A sync rewrites many contacts at once: one inbox reload for the whole burst.
            _handler.RemoveCallbacks(_raise);
            _handler.PostDelayed(_raise, 500);
        }
    }

    private static HashSet<long> GetArchivedThreadIds()
    {
        try
        {
            var raw = Preferences.Default.Get<string>("archived_threads_v1", string.Empty);
            if (string.IsNullOrWhiteSpace(raw))
                return [];

            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
                      .Select(s => long.TryParse(s, out var id) ? id : -1)
                      .Where(id => id > 0)
                      .ToHashSet();
        }
        catch
        {
            return [];
        }
    }

    private sealed class ThreadBuilder
    {
        public long ThreadId { get; init; }
        public string Address { get; init; } = string.Empty;
        public string Snippet { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }
        public int TotalCount { get; set; }
        public int UnreadCount { get; set; }
        public bool HasFailed { get; set; }
        public int SubId { get; set; }
    }
}
