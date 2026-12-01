using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Firebase.Database.Query;

namespace Portal_Studenta.Services
{
    public partial class FirebaseService
    {
        // --- WYDARZENIA GRUPOWE ---

        public async Task PublishGroupEventAsync(string groupCode, FirebaseEvent ev)
        {
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                await _firebase.Child("groups").Child(groupCode).Child("events").Child(ev.Uid).PutAsync(ev);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd publikacji wydarzenia: {FormatFirebaseError(ex)}");
            }
        }

        public async Task DeleteGroupEventAsync(string groupCode, string eventUid)
        {
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                await _firebase.Child("groups").Child(groupCode).Child("events").Child(eventUid).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania wydarzenia: {FormatFirebaseError(ex)}");
            }
        }

        public IObservable<FirebaseEvent> SubscribeToGroupEvents(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return Observable.Empty<FirebaseEvent>();
            var sGroup = SanitizeKey(groupCode).ToUpperInvariant();

            return Observable.Create<FirebaseEvent>(observer =>
            {
                var knownEvents = new Dictionary<string, string>();
                int isChecking = 0;

                async Task CheckForUpdates(CancellationToken ct)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Interlocked.CompareExchange(ref isChecking, 1, 0) != 0) return;
                    try
                    {
                        var events = await GetGroupEventsAsync(sGroup);
                        foreach (var ev in events)
                        {
                            var sig = $"{ev.Start:O}_{ev.End:O}_{ev.Place}_{ev.Desc}_{ev.IsCanceled}_{ev.IsHighPriority}";
                            if (!knownEvents.TryGetValue(ev.Uid, out var oldSig) || oldSig != sig)
                            {
                                knownEvents[ev.Uid] = sig;
                                observer.OnNext(ev);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FirebaseService] Błąd odpytywania zdarzeń grupy ({sGroup}): {FormatFirebaseError(ex)}");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref isChecking, 0);
                    }
                }

                Func<CancellationToken, Task> callback = CheckForUpdates;
                lock (_reactivePollCallbacks)
                {
                    _reactivePollCallbacks.Add(callback);
                }

                _ = Task.Run(() => CheckForUpdates(CancellationToken.None));

                return () =>
                {
                    lock (_reactivePollCallbacks)
                    {
                        _reactivePollCallbacks.Remove(callback);
                    }
                };
            });
        }

        /// <summary>
        /// Pobiera wydarzenia grupy z Firebase RTDB; w przypadku błędu sieci/bazy zwraca <c>null</c>,
        /// aby uniknąć nadpisania lokalnej pamięci podręcznej.
        /// </summary>
        public async Task<List<FirebaseEvent>?> TryGetGroupEventsAsync(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return new List<FirebaseEvent>();
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var events = await _firebase.Child("groups").Child(groupCode).Child("events").OnceAsync<FirebaseEvent>();
                return events?
                    .Where(x => x.Object != null)
                    .Select(x =>
                    {
                        var obj = x.Object;
                        if (string.IsNullOrEmpty(obj.Uid)) obj.Uid = x.Key;
                        return obj;
                    })
                    .ToList() ?? new List<FirebaseEvent>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania wydarzeń grupy: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        public async Task<List<FirebaseEvent>> GetGroupEventsAsync(string groupCode)
        {
            return (await TryGetGroupEventsAsync(groupCode)) ?? new List<FirebaseEvent>();
        }

        // --- WYDARZENIA OSOBISTE (SYNC MIĘDZY URZĄDZENIAMI) ---

        public async Task PublishPersonalEventAsync(string albumNumber, FirebaseEvent ev)
        {
            if (ev == null) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var sUid = SanitizeKey(ev.Uid);
                ev.Uid = sUid;
                await _firebase.Child("users").Child(sAlbum).Child("personal_events").Child(sUid).PutAsync(ev);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd publikacji wydarzenia osobistego: {FormatFirebaseError(ex)}");
            }
        }

        public async Task DeletePersonalEventAsync(string albumNumber, string eventUid)
        {
            if (string.IsNullOrWhiteSpace(eventUid)) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var sUid = SanitizeKey(eventUid);
                await _firebase.Child("users").Child(sAlbum).Child("personal_events").Child(sUid).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania wydarzenia osobistego: {FormatFirebaseError(ex)}");
            }
        }

        /// <summary>
        /// Pobiera wydarzenia osobiste użytkownika z Firebase RTDB; w przypadku błędu sieci/bazy zwraca <c>null</c>,
        /// aby uniknąć wyczyszczenia lokalnych wydarzeń.
        /// </summary>
        public async Task<List<FirebaseEvent>?> TryGetPersonalEventsAsync(string albumNumber)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return new List<FirebaseEvent>();
                var events = await _firebase.Child("users").Child(sAlbum).Child("personal_events").OnceAsync<FirebaseEvent>();
                return events?
                    .Where(x => x.Object != null)
                    .Select(x =>
                    {
                        var obj = x.Object;
                        if (string.IsNullOrEmpty(obj.Uid)) obj.Uid = x.Key;
                        return obj;
                    })
                    .ToList() ?? new List<FirebaseEvent>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania wydarzeń osobistych: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        public async Task<List<FirebaseEvent>> GetPersonalEventsAsync(string albumNumber)
        {
            return (await TryGetPersonalEventsAsync(albumNumber)) ?? new List<FirebaseEvent>();
        }

        // --- MODYFIKACJE GRUPOWE I OSOBISTE ORAZ OBECNOŚCI ---

        public async Task PublishGroupModificationAsync(string groupCode, string key, object mod)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(key) || mod == null) return;
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var safeKey = SanitizeKey(key);
                await _firebase.Child("groups").Child(groupCode).Child("modifications").Child(safeKey).PutAsync(mod);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd publikacji modyfikacji grupowej: {FormatFirebaseError(ex)}");
            }
        }

        public async Task<List<T>?> TryGetGroupModificationsAsync<T>(string groupCode)
        {
            if (string.IsNullOrWhiteSpace(groupCode)) return new List<T>();
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var mods = await _firebase.Child("groups").Child(groupCode).Child("modifications").OnceAsync<T>();
                return mods?.Where(x => x.Object != null).Select(x => x.Object).ToList() ?? new List<T>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania modyfikacji grupowych: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        public async Task<List<T>> GetGroupModificationsAsync<T>(string groupCode)
        {
            return (await TryGetGroupModificationsAsync<T>(groupCode)) ?? new List<T>();
        }

        public async Task DeleteGroupModificationAsync(string groupCode, string key)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || string.IsNullOrWhiteSpace(key)) return;
            try
            {
                groupCode = await ResolveGroupCodeAsync(groupCode);
                var safeKey = SanitizeKey(key);
                await _firebase.Child("groups").Child(groupCode).Child("modifications").Child(safeKey).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania modyfikacji grupowej: {FormatFirebaseError(ex)}");
            }
        }

        public async Task PublishPersonalModificationAsync(string albumNumber, string key, object mod)
        {
            if (string.IsNullOrWhiteSpace(key) || mod == null) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var safeKey = SanitizeKey(key);
                await _firebase.Child("users").Child(sAlbum).Child("modifications").Child(safeKey).PutAsync(mod);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd publikacji modyfikacji osobistej: {FormatFirebaseError(ex)}");
            }
        }

        public async Task<List<T>?> TryGetPersonalModificationsAsync<T>(string albumNumber)
        {
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return new List<T>();
                var mods = await _firebase.Child("users").Child(sAlbum).Child("modifications").OnceAsync<T>();
                return mods?.Where(x => x.Object != null).Select(x => x.Object).ToList() ?? new List<T>();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd pobierania modyfikacji osobistych: {FormatFirebaseError(ex)}");
                return null;
            }
        }

        public async Task<List<T>> GetPersonalModificationsAsync<T>(string albumNumber)
        {
            return (await TryGetPersonalModificationsAsync<T>(albumNumber)) ?? new List<T>();
        }

        public async Task DeletePersonalModificationAsync(string albumNumber, string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var safeKey = SanitizeKey(key);
                await _firebase.Child("users").Child(sAlbum).Child("modifications").Child(safeKey).DeleteAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd usuwania modyfikacji osobistej: {FormatFirebaseError(ex)}");
            }
        }

        public async Task SaveAttendanceAsync(string albumNumber, string courseKey, bool isAttended)
        {
            if (string.IsNullOrWhiteSpace(courseKey)) return;
            try
            {
                var sAlbum = await ResolveCurrentUserUidAsync(albumNumber);
                if (string.IsNullOrEmpty(sAlbum)) return;
                var sCourse = SanitizeKey(courseKey);
                await _firebase.Child("users").Child(sAlbum).Child("attendances").Child(sCourse).PutAsync(isAttended);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FirebaseService] Błąd zapisu obecności: {FormatFirebaseError(ex)}");
            }
        }
    }
}
