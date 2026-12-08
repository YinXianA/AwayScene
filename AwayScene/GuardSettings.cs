using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AwaySceneApp
{
    public sealed class ClipSettings
    {
        public const int MinPlays = 1, MaxPlays = 99;
        public const double MinRate = 0.25, MaxRate = 4.0;

        public string FileName { get; set; }
        public int Plays { get; set; }
        public double Rate { get; set; }

        public ClipSettings()
        {
            Plays = 1;
            Rate = 1.0;
        }
    }

    public sealed class GuardSettings
    {
        public const string DefaultShortcut = "Ctrl+Alt+F9";
        public const string PlaylistSource = "*";
        private const string SettingsFile = "AwayScene.ini";
        private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly HashSet<string> Extensions = new HashSet<string>(
            new[] { ".mp4", ".avi", ".mkv", ".mov", ".ts", ".flv" }, NameComparer);

        public string Shortcut { get; set; }
        public bool Shuffle { get; set; }
        public List<ClipSettings> Clips { get; set; }
        private Dictionary<string, string> displays = new Dictionary<string, string>(NameComparer);
        public Dictionary<string, string> Displays
        {
            get { return displays; }
            set { displays = new Dictionary<string, string>(value, NameComparer); }
        }

        public GuardSettings()
        {
            Shortcut = DefaultShortcut;
            Shuffle = true;
            Clips = new List<ClipSettings>();
        }

        public string GetSource(string id, bool primary)
        {
            string source;
            if (id != null && Displays.TryGetValue(id, out source)) return source;
            return primary ? PlaylistSource : String.Empty;
        }

        private static bool ValidDisplayId(string id)
        {
            if (String.IsNullOrWhiteSpace(id) || id != id.Trim()) return false;
            foreach (char ch in id) if (Char.IsControl(ch)) return false;
            return true;
        }

        private static bool ValidSource(string source)
        {
            return source == String.Empty || source == PlaylistSource || IsSupportedFileName(source);
        }

        private sealed class DisplayAssignment
        {
            internal string Id, Source;
        }

        public static bool IsSupportedFileName(string name)
        {
            if (String.IsNullOrEmpty(name) || name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !Extensions.Contains(Path.GetExtension(name)))
                return false;

            // Win32 also reserves device names when followed by a file extension.
            string stem = name.Substring(0, name.IndexOf('.')).TrimEnd(' ').ToUpperInvariant();
            switch (stem)
            {
                case "CON": case "PRN": case "AUX": case "NUL": case "CONIN$": case "CONOUT$":
                    return false;
            }
            return !(stem.Length == 4 && (stem.StartsWith("LPT", StringComparison.Ordinal) ||
                stem.StartsWith("COM", StringComparison.Ordinal)) && "123456789¹²³".IndexOf(stem[3]) >= 0);
        }

        public static GuardSettings Load(string root)
        {
            var result = new GuardSettings();
            string[] lines;
            string path = Path.Combine(root, SettingsFile);
            try { lines = File.ReadAllLines(path, Utf8); }
            catch (FileNotFoundException) { return result; }
            catch (DirectoryNotFoundException) { return result; }

            var clips = new SortedDictionary<int, ClipSettings>();
            var assignments = new SortedDictionary<int, DisplayAssignment>();
            bool general = false;
            bool firstSection = true;
            ClipSettings clip = null;
            DisplayAssignment display = null;
            foreach (string line in lines)
            {
                string text = line.Trim();
                if (text.Length == 0 || text[0] == ';' || text[0] == '#') continue;
                if (text[0] == '[' && text[text.Length - 1] == ']')
                {
                    string section = text.Substring(1, text.Length - 2).Trim();
                    // Older settings used the product name of that build for their first section.
                    general = firstSection || NameComparer.Equals(section, "AwayScene");
                    firstSection = false;
                    clip = null;
                    display = null;
                    int index;
                    if (section.StartsWith("Clip", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(section.Substring(4), NumberStyles.None, Invariant, out index) &&
                        !clips.TryGetValue(index, out clip))
                    {
                        clip = new ClipSettings();
                        clips.Add(index, clip);
                    }
                    else if (section.StartsWith("Display", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(section.Substring(7), NumberStyles.None, Invariant, out index) &&
                        !assignments.TryGetValue(index, out display))
                    {
                        display = new DisplayAssignment();
                        assignments.Add(index, display);
                    }
                    if (clip != null || display != null) general = false;
                    continue;
                }
                int separator = line.IndexOf('=');
                if (separator < 1) continue;
                string key = line.Substring(0, separator).Trim();
                string value = line.Substring(separator + 1);
                if (general)
                {
                    if (NameComparer.Equals(key, "Hotkey"))
                        result.Shortcut = value.Trim();
                    else if (NameComparer.Equals(key, "Shuffle"))
                    {
                        string token = value.Trim();
                        bool enabled;
                        if (token == "0") enabled = false;
                        else if (token == "1") enabled = true;
                        else if (!bool.TryParse(token, out enabled)) continue;
                        result.Shuffle = enabled;
                    }
                }
                else if (clip != null)
                {
                    if (NameComparer.Equals(key, "FileName")) clip.FileName = value;
                    else if (NameComparer.Equals(key, "Plays"))
                    {
                        int plays;
                        if (int.TryParse(value, NumberStyles.Integer, Invariant, out plays))
                            clip.Plays = Math.Max(ClipSettings.MinPlays, Math.Min(ClipSettings.MaxPlays, plays));
                    }
                    else if (NameComparer.Equals(key, "Rate"))
                    {
                        double rate;
                        if (double.TryParse(value, NumberStyles.Float, Invariant, out rate) &&
                            !double.IsNaN(rate) && !double.IsInfinity(rate))
                            clip.Rate = Math.Max(ClipSettings.MinRate, Math.Min(ClipSettings.MaxRate, rate));
                    }
                }
                else if (display != null)
                {
                    if (NameComparer.Equals(key, "Id")) display.Id = value;
                    else if (NameComparer.Equals(key, "Source")) display.Source = value;
                }
            }
            var names = new HashSet<string>(NameComparer);
            foreach (ClipSettings item in clips.Values)
                if (IsSupportedFileName(item.FileName) && names.Add(item.FileName)) result.Clips.Add(item);
            foreach (DisplayAssignment item in assignments.Values)
                if (ValidDisplayId(item.Id) && ValidSource(item.Source) && !result.Displays.ContainsKey(item.Id))
                    result.Displays.Add(item.Id, item.Source);
            return result;
        }

        public static GuardSettings Scan(string root, GuardSettings saved)
        {
            if (saved == null) throw new ArgumentNullException("saved");
            var result = new GuardSettings { Shortcut = saved.Shortcut, Shuffle = saved.Shuffle, Displays = saved.Displays };
            var available = new SortedDictionary<string, string>(NameComparer);
            try
            {
                foreach (string path in Directory.EnumerateFiles(Path.Combine(root, "PlayList")))
                {
                    string name = Path.GetFileName(path);
                    if (IsSupportedFileName(name)) available[name] = name;
                }
            }
            catch (DirectoryNotFoundException) { return result; }

            foreach (ClipSettings clip in saved.Clips)
            {
                string name;
                if (clip == null || clip.FileName == null || !available.TryGetValue(clip.FileName, out name))
                    continue;
                result.Clips.Add(new ClipSettings { FileName = name, Plays = clip.Plays, Rate = clip.Rate });
                available.Remove(name);
            }
            foreach (string name in available.Values)
                result.Clips.Add(new ClipSettings { FileName = name });
            return result;
        }

        public void Save(string root)
        {
            if (String.IsNullOrWhiteSpace(Shortcut)) throw new FormatException("请输入启动快捷键。");
            string shortcut = Hotkey.Parse(Shortcut).Label;
            if (Clips == null) throw new InvalidDataException("播放列表无效。");
            var names = new HashSet<string>(NameComparer);
            var text = new StringBuilder();
            text.AppendLine("[AwayScene]");
            text.AppendLine("Hotkey=" + shortcut);
            text.AppendLine("Shuffle=" + (Shuffle ? "1" : "0"));
            for (int i = 0; i < Clips.Count; i++)
            {
                ClipSettings clip = Clips[i];
                if (clip == null || !IsSupportedFileName(clip.FileName) || !names.Add(clip.FileName))
                    throw new InvalidDataException("播放列表包含无效或重复的文件名。");
                if (clip.Plays < ClipSettings.MinPlays || clip.Plays > ClipSettings.MaxPlays ||
                    double.IsNaN(clip.Rate) || double.IsInfinity(clip.Rate) ||
                    clip.Rate < ClipSettings.MinRate || clip.Rate > ClipSettings.MaxRate)
                    throw new InvalidDataException("播放次数或倍速无效：" + clip.FileName);
                text.AppendLine();
                text.AppendLine("[Clip" + i.ToString(Invariant) + "]");
                text.AppendLine("FileName=" + clip.FileName);
                text.AppendLine("Plays=" + clip.Plays.ToString(Invariant));
                text.AppendLine("Rate=" + clip.Rate.ToString("R", Invariant));
            }
            int index = 0;
            foreach (var display in new SortedDictionary<string, string>(Displays, NameComparer))
            {
                if (!ValidDisplayId(display.Key) || !ValidSource(display.Value))
                    throw new InvalidDataException("显示器或其指定的视频文件名无效。");
                text.AppendLine();
                text.AppendLine("[Display" + (index++).ToString(Invariant) + "]");
                text.AppendLine("Id=" + display.Key);
                text.AppendLine("Source=" + display.Value);
            }

            string path = Path.Combine(root, SettingsFile);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, Utf8))
                {
                    writer.Write(text.ToString());
                    writer.Flush();
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }
    }
}
