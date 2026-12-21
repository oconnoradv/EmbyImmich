using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace EmbyImmich
{
    [Route("/EmbyImmich/SettingsLock", "GET")]
    [Authenticated(Roles = "Admin")]
    public sealed class GetImmichSettingsLock : IReturn<SettingsLockResponse> { }

    [Route("/EmbyImmich/SettingsLock", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class SetImmichSettingsLock : IReturn<SettingsLockResponse>
    {
        public bool? Locked { get; set; }
    }

    public sealed class SettingsLockResponse
    {
        public bool Locked { get; set; }
    }

    public sealed class SettingsLockService : IService, IRequiresRequest
    {
        public IRequest Request { get; set; }

        public object Get(GetImmichSettingsLock request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            return new SettingsLockResponse { Locked = Plugin.Instance.SettingsLock.Read() };
        }

        public object Post(SetImmichSettingsLock request)
        {
            if (Request == null) throw new UnauthorizedAccessException("Administrator access is required.");
            if (request?.Locked == null) throw new ArgumentException("Specify Locked as true or false.");
            return new SettingsLockResponse { Locked = Plugin.Instance.SettingsLock.Set(request.Locked.Value) };
        }
    }

    internal sealed class SettingsLockStore
    {
        private readonly object sync = new object();
        private readonly string path;
        private readonly SemaphoreSlim operationGate;

        internal SettingsLockStore(string path, SemaphoreSlim operationGate)
        {
            this.path = path ?? throw new ArgumentNullException(nameof(path));
            this.operationGate = operationGate ?? throw new ArgumentNullException(nameof(operationGate));
        }

        internal bool Read()
        {
            lock (sync) return ReadCore();
        }

        internal bool Set(bool locked)
        {
            if (!operationGate.Wait(0))
                throw new InvalidOperationException("Wait for the active operation before changing the settings lock.");
            try
            {
                lock (sync)
                {
                    ReadCore();
                    Write(locked);
                    return locked;
                }
            }
            finally { operationGate.Release(); }
        }

        // Call only while holding operationGate. Persist the lock before any mutation.
        internal void BeginOperation(bool requiresUnlocked)
        {
            lock (sync)
            {
                var locked = ReadCore();
                if (requiresUnlocked && locked)
                    throw new InvalidOperationException("Settings are locked. Unlock settings before making this change.");
                if (!locked) Write(true);
            }
        }

        internal void Reset() { lock (sync) Plugin.DeleteSettingsFile(path); }

        private bool ReadCore()
        {
            try
            {
                var state = JsonSerializer.Deserialize<LockFile>(File.ReadAllText(path, Encoding.UTF8));
                if (state?.Locked == null) throw new InvalidDataException("The settings lock file is invalid.");
                return state.Locked.Value;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private void Write(bool locked)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(new LockFile { Locked = locked }), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private sealed class LockFile
        {
            public LockFile() { }
            public bool? Locked { get; set; }
        }
    }
}
