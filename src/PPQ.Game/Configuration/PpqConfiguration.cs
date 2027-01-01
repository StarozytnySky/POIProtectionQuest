using System;
using System.Globalization;
using System.IO;
using System.Xml;

namespace POIProtectionQuest.Configuration
{
    /// <summary>Contains validated PPQ settings loaded from Config/ppq.xml.</summary>
    internal sealed class PpqConfiguration
    {
        public bool Enabled { get; private set; } = true;
        public bool ProtectBlockDamage { get; private set; } = true;
        public bool ProtectLootContainers { get; private set; } = true;
        public bool ProtectBlockActivation { get; private set; } = true;
        public bool DenyUnresolvedPlayerRequests { get; private set; }
        public bool AllowOwner { get; private set; } = true;
        public bool AllowParty { get; private set; } = true;
        public bool AllowAllies { get; private set; } = true;
        public bool AllowAdmins { get; private set; } = true;
        public int AdminPermissionLevel { get; private set; }
        public bool LeaseEnabled { get; private set; } = true;
        public int DurationSeconds { get; private set; } = 10;
        public int RefreshIntervalSeconds { get; private set; } = 2;
        public int CompletionGraceSeconds { get; private set; } = 10;
        public int CleanupIntervalSeconds { get; private set; } = 1;
        public bool NotificationsEnabled { get; private set; } = true;
        public int NotificationRefreshSeconds { get; private set; } = 2;
        public int BuffDurationSeconds { get; private set; } = 10;
        public int BuffRefreshRemainingSeconds { get; private set; } = 7;
        public bool UseBuffs { get; private set; } = true;
        public bool UseChatFallback { get; private set; } = true;
        public int ManualLockDurationSeconds { get; private set; } = 600;
        public bool LogUnresolvedQuestPois { get; private set; } = true;
        public bool LogMissingHarmonyTargets { get; private set; } = true;
        public bool LogUnresolvedProtectionContext { get; private set; } = true;
        public string FilePath { get; private set; } = string.Empty;

        /// <summary>Loads configuration, creating a default file when it does not exist.</summary>
        public static PpqConfiguration Load(string modPath)
        {
            string path = Path.Combine(modPath, "Config", "ppq.xml");
            PpqConfiguration result = new PpqConfiguration { FilePath = path };
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? modPath);

            if (!File.Exists(path))
            {
                result.SaveDefaults();
                return result;
            }

            XmlDocument document = new XmlDocument { XmlResolver = null };
            document.Load(path);
            XmlElement? root = document.DocumentElement;
            if (root == null || !string.Equals(root.Name, "PPQ", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The root element in ppq.xml must be <PPQ>.");
            }

            XmlElement? general = root["General"];
            XmlElement? protection = root["Protection"];
            XmlElement? access = root["Access"];
            XmlElement? lease = root["ProtectionLease"];
            XmlElement? notifications = root["Notifications"];
            XmlElement? administration = root["Administration"];
            XmlElement? diagnostics = root["Diagnostics"];

            result.Enabled = ReadBool(general, "Enabled", result.Enabled);
            result.ProtectBlockDamage = ReadBool(protection, "ProtectBlockDamage", result.ProtectBlockDamage);
            result.ProtectLootContainers = ReadBool(protection, "ProtectLootContainers", result.ProtectLootContainers);
            result.ProtectBlockActivation = ReadBool(protection, "ProtectBlockActivation", result.ProtectBlockActivation);
            result.DenyUnresolvedPlayerRequests = ReadBool(protection, "DenyUnresolvedPlayerRequests", result.DenyUnresolvedPlayerRequests);
            result.AllowOwner = ReadBool(access, "AllowOwner", result.AllowOwner);
            result.AllowParty = ReadBool(access, "AllowParty", result.AllowParty);
            result.AllowAllies = ReadBool(access, "AllowAllies", result.AllowAllies);
            result.AllowAdmins = ReadBool(access, "AllowAdmins", result.AllowAdmins);
            result.AdminPermissionLevel = ReadInt(access, "AdminPermissionLevel", result.AdminPermissionLevel, 0, 1000);
            result.LeaseEnabled = ReadBool(lease, "Enabled", result.LeaseEnabled);
            result.DurationSeconds = ReadInt(lease, "DurationSeconds", result.DurationSeconds, 2, 300);
            result.RefreshIntervalSeconds = ReadInt(lease, "RefreshIntervalSeconds", result.RefreshIntervalSeconds, 1, 120);
            result.CompletionGraceSeconds = ReadInt(lease, "CompletionGraceSeconds", result.CompletionGraceSeconds, 0, 300);
            result.CleanupIntervalSeconds = ReadInt(lease, "CleanupIntervalSeconds", result.CleanupIntervalSeconds, 1, 60);
            if (result.RefreshIntervalSeconds >= result.DurationSeconds)
                result.RefreshIntervalSeconds = Math.Max(1, result.DurationSeconds / 2);
            result.NotificationsEnabled = ReadBool(notifications, "Enabled", result.NotificationsEnabled);
            result.NotificationRefreshSeconds = ReadInt(notifications, "RefreshIntervalSeconds", result.NotificationRefreshSeconds, 1, 30);
            result.BuffDurationSeconds = ReadInt(notifications, "BuffDurationSeconds", result.BuffDurationSeconds, 3, 60);
            // Migrate the previous 5-second default to the new seamless 10-second HUD lease.
            if (notifications != null && !notifications.HasAttribute("BuffRefreshRemainingSeconds")
                && result.BuffDurationSeconds <= 5)
            {
                result.BuffDurationSeconds = 10;
            }
            if (result.BuffDurationSeconds <= result.NotificationRefreshSeconds)
                result.BuffDurationSeconds = Math.Min(60, result.NotificationRefreshSeconds + 2);
            result.BuffRefreshRemainingSeconds = ReadInt(notifications, "BuffRefreshRemainingSeconds",
                result.BuffRefreshRemainingSeconds, 1,
                Math.Max(1, result.BuffDurationSeconds - result.NotificationRefreshSeconds));
            result.UseBuffs = ReadBool(notifications, "UseBuffs", result.UseBuffs);
            result.UseChatFallback = ReadBool(notifications, "UseChatFallback", result.UseChatFallback);
            result.ManualLockDurationSeconds = ReadInt(administration, "ManualLockDurationSeconds", result.ManualLockDurationSeconds, 10, 86400);
            result.LogUnresolvedQuestPois = ReadBool(diagnostics, "LogUnresolvedQuestPois", result.LogUnresolvedQuestPois);
            result.LogMissingHarmonyTargets = ReadBool(diagnostics, "LogMissingHarmonyTargets", result.LogMissingHarmonyTargets);
            result.LogUnresolvedProtectionContext = ReadBool(diagnostics, "LogUnresolvedProtectionContext", result.LogUnresolvedProtectionContext);
            return result;
        }

        /// <summary>Creates in-memory defaults for recovery from a missing or invalid configuration file.</summary>
        public static PpqConfiguration CreateDefaults(string modPath)
        {
            PpqConfiguration result = new PpqConfiguration
            {
                FilePath = Path.Combine(modPath, "Config", "ppq.xml")
            };
            Directory.CreateDirectory(Path.GetDirectoryName(result.FilePath) ?? modPath);
            if (!File.Exists(result.FilePath)) result.SaveDefaults();
            return result;
        }

        /// <summary>Returns a human-readable summary of the effective protection timing.</summary>
        public string DescribeLease()
        {
            return "lease=" + DurationSeconds + "s, refresh=" + RefreshIntervalSeconds
                + "s, completion grace=" + CompletionGraceSeconds + "s, cleanup=" + CleanupIntervalSeconds
                + "s, HUD buff=" + BuffDurationSeconds + "s (refresh at " + BuffRefreshRemainingSeconds + "s remaining)";
        }

        /// <summary>Writes the built-in defaults to the expected configuration path.</summary>
        private void SaveDefaults()
        {
            string content = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"
                + "<PPQ>\n  <General Enabled=\"true\" />\n"
                + "  <Protection ProtectBlockDamage=\"true\" ProtectLootContainers=\"true\" ProtectBlockActivation=\"true\" DenyUnresolvedPlayerRequests=\"false\" />\n"
                + "  <Access AllowOwner=\"true\" AllowParty=\"true\" AllowAllies=\"true\" AllowAdmins=\"true\" AdminPermissionLevel=\"0\" />\n"
                + "  <ProtectionLease Enabled=\"true\" DurationSeconds=\"10\" RefreshIntervalSeconds=\"2\" CompletionGraceSeconds=\"10\" CleanupIntervalSeconds=\"1\" />\n"
                + "  <Notifications Enabled=\"true\" RefreshIntervalSeconds=\"2\" BuffDurationSeconds=\"10\" BuffRefreshRemainingSeconds=\"7\" UseBuffs=\"true\" UseChatFallback=\"true\" />\n"
                + "  <Administration ManualLockDurationSeconds=\"600\" />\n"
                + "  <Diagnostics LogUnresolvedQuestPois=\"true\" LogMissingHarmonyTargets=\"true\" LogUnresolvedProtectionContext=\"true\" />\n</PPQ>\n";
            File.WriteAllText(FilePath, content);
        }

        /// <summary>Reads a boolean XML attribute or returns its fallback value.</summary>
        private static bool ReadBool(XmlElement? element, string name, bool fallback)
        {
            return element == null || !bool.TryParse(element.GetAttribute(name), out bool value) ? fallback : value;
        }

        /// <summary>Reads and clamps an integer XML attribute.</summary>
        private static int ReadInt(XmlElement? element, string name, int fallback, int min, int max)
        {
            if (element == null || !int.TryParse(element.GetAttribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return fallback;
            return Math.Max(min, Math.Min(max, value));
        }
    }
}
