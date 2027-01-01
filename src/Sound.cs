using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace StayDown
{
    // Mutes apps in the Windows volume mixer and unmutes them afterwards.
    // Windows remembers a mute even after the app closes, so the ones made here are kept in a file until they are undone.
    public static class Sound
    {
        static readonly HashSet<string> muted = Load();      // mixer entries muted here, not ones the user muted
        static int idle;
        static string lastError;

        // Call on every tick. Mutes these apps and unmutes any that are no longer listed.
        public static void KeepMuted(Targets targets)
        {
            if (!targets.None) idle = 0;
            else if (muted.Count == 0 || idle++ % 10 != 0) return;      // only waiting for a closed app to come back

            HashSet<string> undone = new HashSet<string>(), kept = new HashSet<string>();
            try
            {
                IMMDeviceEnumerator devices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                IMMDeviceCollection found = null;
                try
                {
                    devices.EnumAudioEndpoints(0, 1, out found);      // every active output, not just the default
                    int count; found.GetCount(out count);
                    for (int i = 0; i < count; i++)
                    {
                        IMMDevice device; found.Item(i, out device);
                        try { Visit(device, targets, undone, kept); }
                        catch (Exception e) { LogOnce(e); }      // it may have just been unplugged
                        finally { Marshal.ReleaseComObject(device); }
                    }
                }
                finally
                {
                    if (found != null) Marshal.ReleaseComObject(found);
                    Marshal.ReleaseComObject(devices);
                }
            }
            catch (Exception e) { LogOnce(e); }

            undone.ExceptWith(kept);      // apps can share a mixer entry, so keep it while one of them is still muted
            if (undone.Count == 0) return;
            muted.ExceptWith(undone);
            Save();
        }

        static void Visit(IMMDevice device, Targets targets, HashSet<string> undone, HashSet<string> kept)
        {
            Guid iid = typeof(IAudioSessionManager2).GUID;
            object manager; device.Activate(ref iid, 23, IntPtr.Zero, out manager);
            IAudioSessionEnumerator list = null;
            try
            {
                ((IAudioSessionManager2)manager).GetSessionEnumerator(out list);
                int count; list.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    object session; list.GetSession(i, out session);
                    try { Apply((IAudioSessionControl2)session, (ISimpleAudioVolume)session, targets, undone, kept); }
                    catch (Exception e) { LogOnce(e); }      // one bad entry mustn't stop the rest
                    finally { Marshal.ReleaseComObject(session); }
                }
            }
            finally
            {
                if (list != null) Marshal.ReleaseComObject(list);
                Marshal.ReleaseComObject(manager);
            }
        }

        // Apps built on WebView2 play sound from its helper processes, so look up to the app that started them
        static uint AppOf(uint pid)
        {
            for (int i = 0; i < 3 && Exe.Of(pid).Name.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase); i++) pid = Win.ParentOf(pid);
            return pid;
        }

        static void Apply(IAudioSessionControl2 session, ISimpleAudioVolume volume, Targets targets, HashSet<string> undone, HashSet<string> kept)
        {
            int state; session.GetState(out state);
            if (state == 2) return;      // its app has closed
            uint pid; session.GetProcessId(out pid);
            string id; session.GetSessionIdentifier(out id);
            bool silent; volume.GetMute(out silent);
            Guid none = Guid.Empty;
            if (targets.Match(pid) != null || targets.Match(AppOf(pid)) != null)
            {
                kept.Add(id);
                if (silent) return;
                if (muted.Add(id)) Save();      // first, so a crash can't leave the app muted for good
                volume.SetMute(true, ref none);
            }
            else if (muted.Contains(id))
            {
                if (silent) volume.SetMute(false, ref none);
                undone.Add(id);
            }
        }

        // The file is in the user's own folder, so nothing wrong with it may stop the app from starting
        static HashSet<string> Load()
        {
            try { if (File.Exists(Store.MutedFile)) return new HashSet<string>(Store.FromJson<List<string>>(File.ReadAllText(Store.MutedFile))); }
            catch (Exception e) { Store.Log(e); }
            return new HashSet<string>();
        }

        static void Save()
        {
            try { Store.Write(Store.MutedFile, Store.ToJson(muted.ToList())); }
            catch (Exception e) { LogOnce(e); }
        }

        // This runs twice a second, so don't fill the log with the same problem
        static void LogOnce(Exception e)
        {
            if (e.Message == lastError) return;
            lastError = e.Message;
            Store.Log(e);
        }

        // ---- Windows Core Audio. Methods must stay in this order, and the unused ones only hold their place.

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            void EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection devices);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            void GetCount(out int count);
            void Item(int index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            void Activate(ref Guid iid, int context, IntPtr options, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2
        {
            void GetAudioSessionControl();
            void GetSimpleAudioVolume();
            void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator
        {
            void GetCount(out int count);
            void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl2
        {
            void GetState(out int state);
            void GetDisplayName();
            void SetDisplayName();
            void GetIconPath();
            void SetIconPath();
            void GetGroupingParam();
            void SetGroupingParam();
            void RegisterAudioSessionNotification();
            void UnregisterAudioSessionNotification();
            void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            void GetSessionInstanceIdentifier();
            void GetProcessId(out uint pid);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISimpleAudioVolume
        {
            void SetMasterVolume();
            void GetMasterVolume();
            void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
            void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }
    }
}
