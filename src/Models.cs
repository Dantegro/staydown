using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace StayDown
{
    // One exe behind an app, so a renamed or moved copy is still recognized
    [DataContract]
    public class AppFile
    {
        [DataMember(Name = "name")] public string Name;      // the process name it's listed under
        [DataMember(Name = "path")] public string Path;      // where it was when it was added, only for showing
        [DataMember(Name = "print")] public string Print;
    }

    [DataContract]
    public class Preset
    {
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "minimize")] public List<string> Apps;
        [DataMember(Name = "files", EmitDefaultValue = false)] public List<AppFile> Files;      // null if there are none
        [DataMember(Name = "mute", EmitDefaultValue = false)] public bool Mute;
    }

    [DataContract]
    public class PresetFile
    {
        [DataMember(Name = "presets")] public List<Preset> Presets;
        [DataMember(Name = "lastId", EmitDefaultValue = false)] public string LastId;            // the preset and length of the last timer
        [DataMember(Name = "lastMinutes", EmitDefaultValue = false)] public int LastMinutes;
    }

    // A session carries its own app list, so editing a preset cannot weaken a running block
    [DataContract]
    public class Session
    {
        [DataMember(Name = "id", EmitDefaultValue = false)] public string Id;      // shared with the files that extend it
        [DataMember(Name = "presetId", EmitDefaultValue = false)] public string PresetId;      // missing from older sessions
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "apps")] public List<string> Apps;
        [DataMember(Name = "files", EmitDefaultValue = false)] public List<AppFile> Files;
        [DataMember(Name = "mute", EmitDefaultValue = false)] public bool Mute;
        [DataMember(Name = "endTicks")] public long EndTicks;
        [DataMember(Name = "break", EmitDefaultValue = false)] public int Break;      // total minutes of breaks allowed
    }

    [DataContract]
    public class Slot
    {
        [DataMember(Name = "presetId")] public string PresetId;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "apps")] public List<string> Apps;
        [DataMember(Name = "files", EmitDefaultValue = false)] public List<AppFile> Files;
        [DataMember(Name = "mute", EmitDefaultValue = false)] public bool Mute;
        [DataMember(Name = "days")] public List<string> Days;
        [DataMember(Name = "start")] public string Start;
        [DataMember(Name = "end")] public string End;
        [DataMember(Name = "break", EmitDefaultValue = false)] public int Break;
    }

    [DataContract]
    public class Schedule
    {
        [DataMember(Name = "on")] public bool On;
        [DataMember(Name = "skipUntilTicks")] public long SkipUntilTicks;
        [DataMember(Name = "timeZone")] public string TimeZone;      // Windows time zone id
        [DataMember(Name = "slots")] public List<Slot> Slots;
    }

    public class Block
    {
        public string Key;        // the same for as long as this block runs, even after a restart
        public int Break;
        public string Name;
        public List<string> Apps;
        public List<AppFile> Files;
        public bool Mute;
        public DateTime End;      // UTC
        public bool Scheduled;
    }

    public class UserError : Exception { public UserError(string m) : base(m) { } }
}
