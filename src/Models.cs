using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace StayDown
{
    [DataContract]
    public class Preset
    {
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "minimize")] public List<string> Apps;
    }

    [DataContract]
    public class PresetFile
    {
        [DataMember(Name = "presets")] public List<Preset> Presets;
    }

    // A session carries its own app list, so editing a preset cannot weaken a running block
    [DataContract]
    public class Session
    {
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "apps")] public List<string> Apps;
        [DataMember(Name = "endTicks")] public long EndTicks;
    }

    [DataContract]
    public class Slot
    {
        [DataMember(Name = "presetId")] public string PresetId;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "apps")] public List<string> Apps;
        [DataMember(Name = "days")] public List<string> Days;
        [DataMember(Name = "start")] public string Start;
        [DataMember(Name = "end")] public string End;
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
        public string Name;
        public List<string> Apps;
        public DateTime End;      // UTC
        public bool Scheduled;
    }

    public class UserError : Exception { public UserError(string m) : base(m) { } }
}
