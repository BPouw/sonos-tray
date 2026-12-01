// Sonos Tray - control your Sonos speakers from the Windows notification area.
//
// Left-click the tray icon  : now playing, play/pause/skip, volume + mute, link/unlink.
// Middle-click the tray icon: play/pause.
// Right-click the tray icon : link / unlink, start with Windows, find speakers again, exit.
//
// Talks to the speakers directly on the home network (the same local UPnP commands the
// Sonos app uses). Network calls run on a background thread so the UI never waits.
// Follows the Windows light/dark setting and accent color.
//
// Build: run build.ps1 in the repository root. It uses the C# compiler that ships with
// Windows (.NET Framework 4.x), so nothing needs to be installed.
// Install: bin\SonosTray.exe --install
//
// Written for C# 5 (the language version of that compiler).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

[assembly: AssemblyTitle("Sonos Tray")]
[assembly: AssemblyProduct("Sonos Tray")]
[assembly: AssemblyVersion("1.2.0.0")]

namespace SonosTray
{
    // ================================================================== model

    class Speaker
    {
        public string Name, Uuid, Ip;
        public bool IsHomeTheater, Muted;
        public int Volume = -1;
    }

    class Group
    {
        public Speaker Coordinator;
        public List<Speaker> Members = new List<Speaker>();
        public string TransportState = "";
        public int GroupVolume = -1;
        public bool GroupMuted;

        // Now playing
        public string Source = "none"; // music | radio | tv | linein | none
        public string Title = "", Subtitle = "", ArtUrl = "";
        public bool PcAudio; // the group's lead speaker is playing this PC's sound over Bluetooth

        public string Name
        {
            get
            {
                var ordered = new[] { Coordinator }.Concat(Members.Where(m => m.Uuid != Coordinator.Uuid).OrderBy(m => m.Name));
                return string.Join(" + ", ordered.Select(m => m.Name));
            }
        }

        public bool IsPlaying { get { return TransportState == "PLAYING" || TransportState == "TRANSITIONING"; } }
        public bool CanPlayPause { get { return Source == "music" || Source == "radio"; } }
        public bool CanSkip { get { return Source == "music"; } }
    }

    class SonosState
    {
        public List<Group> Groups = new List<Group>();
        // Speakers this PC can play through over Bluetooth, by speaker UUID.
        public Dictionary<string, PcAudioInfo> PcAudio = new Dictionary<string, PcAudioInfo>();
        public int SpeakerCount { get { return Groups.Sum(g => g.Members.Count); } }
        // Changes only when the layout changes (groups, or which speakers have Bluetooth), not on volume/playback.
        public string Signature
        {
            get
            {
                return string.Join("|", Groups.Select(g => g.Coordinator.Uuid + ":" +
                    string.Join(",", g.Members.Select(m => m.Uuid + "=" + m.Name)))) +
                    "|pc:" + string.Join(",", PcAudio.Keys.OrderBy(k => k));
            }
        }
    }

    // ================================================================== Sonos local API

    static class Sonos
    {
        const string AV = "urn:schemas-upnp-org:service:AVTransport:1", AVPath = "/MediaRenderer/AVTransport/Control";
        const string RC = "urn:schemas-upnp-org:service:RenderingControl:1", RCPath = "/MediaRenderer/RenderingControl/Control";
        const string GRC = "urn:schemas-upnp-org:service:GroupRenderingControl:1", GRCPath = "/MediaRenderer/GroupRenderingControl/Control";
        const string ZGT = "urn:schemas-upnp-org:service:ZoneGroupTopology:1", ZGTPath = "/ZoneGroupTopology/Control";
        const string DC = "http://purl.org/dc/elements/1.1/", UPNP = "urn:schemas-upnp-org:metadata-1-0/upnp/", RNS = "urn:schemas-rinconnetworks-com:metadata-1-0/";

        static readonly string KnownIpsPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "speakers.txt");

        static XmlElement Call(string ip, string path, string service, string action, params string[] args)
        {
            var sb = new StringBuilder();
            for (int i = 0; i + 1 < args.Length; i += 2)
                sb.Append('<').Append(args[i]).Append('>').Append(SecurityElement.Escape(args[i + 1])).Append("</").Append(args[i]).Append('>');
            string body = "<?xml version=\"1.0\" encoding=\"utf-8\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
                          "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:" + action + " xmlns:u=\"" + service + "\">" +
                          sb + "</u:" + action + "></s:Body></s:Envelope>";
            byte[] bytes = Encoding.UTF8.GetBytes(body);

            var req = (HttpWebRequest)WebRequest.Create("http://" + ip + ":1400" + path);
            req.Method = "POST";
            req.Proxy = null;
            req.Timeout = 2500;
            req.ReadWriteTimeout = 2500;
            req.ContentType = "text/xml; charset=\"utf-8\"";
            req.ContentLength = bytes.Length;
            req.Headers.Add("SOAPACTION", "\"" + service + "#" + action + "\"");
            using (Stream s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
            using (WebResponse resp = req.GetResponse())
            using (var reader = new StreamReader(resp.GetResponseStream()))
            {
                var doc = new XmlDocument();
                doc.LoadXml(reader.ReadToEnd());
                return (XmlElement)doc.GetElementsByTagName(action + "Response", service)[0];
            }
        }

        static string Child(XmlElement e, string name)
        {
            XmlElement c = e == null ? null : e[name];
            return c == null ? "" : c.InnerText;
        }

        static string Tag(XmlDocument d, string local, string ns)
        {
            XmlNodeList l = d.GetElementsByTagName(local, ns);
            return l.Count > 0 ? l[0].InnerText.Trim() : "";
        }

        public static string Friendly(Exception ex)
        {
            var we = ex as WebException;
            if (we != null && we.Response is HttpWebResponse) return "The speaker couldn't do that right now.";
            return "Couldn't reach the speaker. Is it switched on and on the same network?";
        }

        static List<string> Discover()
        {
            var found = new List<string>();
            using (var udp = new UdpClient())
            {
                udp.Client.ReceiveTimeout = 1200;
                byte[] msg = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\n" +
                                                     "MX: 1\r\nST: urn:schemas-upnp-org:device:ZonePlayer:1\r\n\r\n");
                var ep = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                try
                {
                    udp.Send(msg, msg.Length, ep);
                    udp.Send(msg, msg.Length, ep);
                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    while (true)
                    {
                        udp.Receive(ref remote);
                        string ip = remote.Address.ToString();
                        if (!found.Contains(ip)) found.Add(ip);
                    }
                }
                catch (SocketException) { } // receive timeout = done
            }
            return found;
        }

        static List<string> LoadKnownIps()
        {
            try { return File.Exists(KnownIpsPath) ? File.ReadAllLines(KnownIpsPath).Where(l => l.Trim().Length > 0).ToList() : new List<string>(); }
            catch { return new List<string>(); }
        }

        public static void ForgetKnownIps()
        {
            try { File.Delete(KnownIpsPath); } catch { }
        }

        public static SonosState FetchTopology()
        {
            var tried = new HashSet<string>();
            for (int round = 0; round < 2; round++)
            {
                List<string> candidates = round == 0 ? LoadKnownIps() : Discover();
                foreach (string ip in candidates)
                {
                    if (!tried.Add(ip)) continue;
                    XmlElement resp;
                    try { resp = Call(ip, ZGTPath, ZGT, "GetZoneGroupState"); }
                    catch { continue; }

                    var doc = new XmlDocument();
                    doc.LoadXml(Child(resp, "ZoneGroupState"));
                    var st = new SonosState();
                    foreach (XmlElement g in doc.SelectNodes("//ZoneGroups/ZoneGroup"))
                    {
                        var grp = new Group();
                        foreach (XmlElement m in g.SelectNodes("ZoneGroupMember"))
                        {
                            if (m.GetAttribute("Invisible") == "1") continue; // bonded subs / surrounds
                            var sp = new Speaker
                            {
                                Name = m.GetAttribute("ZoneName"),
                                Uuid = m.GetAttribute("UUID"),
                                Ip = new Uri(m.GetAttribute("Location")).Host,
                                IsHomeTheater = m.HasAttribute("HTSatChanMapSet"),
                            };
                            grp.Members.Add(sp);
                            if (sp.Uuid == g.GetAttribute("Coordinator")) grp.Coordinator = sp;
                        }
                        if (grp.Coordinator != null) st.Groups.Add(grp);
                    }
                    st.Groups = st.Groups.OrderBy(x => x.Name).ToList();

                    var ips = st.Groups.SelectMany(x => x.Members).Select(m => m.Ip).Distinct().OrderBy(x => x).ToList();
                    if (!ips.SequenceEqual(LoadKnownIps()))
                        try { File.WriteAllLines(KnownIpsPath, ips); } catch { }
                    return st;
                }
            }
            return new SonosState();
        }

        public static SonosState FetchFull()
        {
            SonosState st = FetchTopology();
            foreach (Group g in st.Groups)
            {
                try { g.TransportState = GetTransportState(g.Coordinator.Ip); } catch { }
                try { FillNowPlaying(g); } catch { }
                if (g.Members.Count > 1)
                {
                    try { g.GroupVolume = GetGroupVolumeFresh(g.Coordinator.Ip); } catch { }
                    try { g.GroupMuted = GetMute(true, g.Coordinator.Ip); } catch { }
                }
                foreach (Speaker m in g.Members)
                {
                    try { m.Volume = GetVolume(m.Ip); } catch { }
                    try { m.Muted = GetMute(false, m.Ip); } catch { }
                }
            }
            return st;
        }

        static void FillNowPlaying(Group g)
        {
            string ip = g.Coordinator.Ip;
            XmlElement r = Call(ip, AVPath, AV, "GetPositionInfo", "InstanceID", "0");
            string uri = Child(r, "TrackURI"), meta = Child(r, "TrackMetaData");
            string title = "", artist = "", album = "", art = "", stream = "";
            if (meta.StartsWith("<"))
            {
                try
                {
                    var d = new XmlDocument();
                    d.LoadXml(meta);
                    title = Tag(d, "title", DC);
                    artist = Tag(d, "creator", DC);
                    album = Tag(d, "album", UPNP);
                    art = Tag(d, "albumArtURI", UPNP);
                    stream = Tag(d, "streamContent", RNS);
                    if (stream.StartsWith("ZPSTR_")) stream = ""; // "connecting", "buffering"...
                }
                catch { }
            }
            if (art.StartsWith("/")) art = "http://" + ip + ":1400" + art;
            g.ArtUrl = art;

            if (uri.StartsWith("x-sonos-htastream:"))
            {
                g.Source = "tv"; g.Title = "TV"; g.Subtitle = "Sound from the TV"; g.ArtUrl = "";
            }
            else if (uri.StartsWith("x-rincon-stream:"))
            {
                g.Source = "linein"; g.Title = "Line-in"; g.Subtitle = "Sound from the line-in input"; g.ArtUrl = "";
            }
            else if (uri.Length == 0)
            {
                g.Source = "none"; g.Title = "Nothing playing"; g.Subtitle = "Start something from Spotify or the Sonos app"; g.ArtUrl = "";
            }
            else if (stream.Length > 0 || uri.StartsWith("x-sonosapi-stream:") || uri.StartsWith("x-rincon-mp3radio:") ||
                     uri.StartsWith("aac:") || uri.StartsWith("x-sonosapi-hls:"))
            {
                g.Source = "radio";
                g.Title = stream.Length > 0 ? stream : (title.Length > 0 ? title : "Radio");
                g.Subtitle = stream.Length > 0 ? title : "Radio";
            }
            else
            {
                g.Source = "music";
                g.Title = title.Length > 0 ? title : "Unknown track";
                g.Subtitle = artist.Length > 0 ? artist : album;
            }
        }

        public static string GetTransportState(string ip)
        {
            return Child(Call(ip, AVPath, AV, "GetTransportInfo", "InstanceID", "0"), "CurrentTransportState");
        }

        public static void Play(string ip) { Call(ip, AVPath, AV, "Play", "InstanceID", "0", "Speed", "1"); }
        public static void Next(string ip) { Call(ip, AVPath, AV, "Next", "InstanceID", "0"); }
        public static void Previous(string ip) { Call(ip, AVPath, AV, "Previous", "InstanceID", "0"); }

        public static void Pause(string ip)
        {
            try { Call(ip, AVPath, AV, "Pause", "InstanceID", "0"); }
            catch (WebException) { Call(ip, AVPath, AV, "Stop", "InstanceID", "0"); } // radio can't pause
        }

        public static int GetVolume(string ip)
        {
            return int.Parse(Child(Call(ip, RCPath, RC, "GetVolume", "InstanceID", "0", "Channel", "Master"), "CurrentVolume"));
        }

        public static void SetVolume(string ip, int v)
        {
            Call(ip, RCPath, RC, "SetVolume", "InstanceID", "0", "Channel", "Master", "DesiredVolume", v.ToString());
        }

        public static bool GetMute(bool group, string ip)
        {
            XmlElement r = group ? Call(ip, GRCPath, GRC, "GetGroupMute", "InstanceID", "0")
                                 : Call(ip, RCPath, RC, "GetMute", "InstanceID", "0", "Channel", "Master");
            return Child(r, "CurrentMute") == "1";
        }

        public static void SetMute(bool group, string ip, bool muted)
        {
            string v = muted ? "1" : "0";
            if (group) Call(ip, GRCPath, GRC, "SetGroupMute", "InstanceID", "0", "DesiredMute", v);
            else Call(ip, RCPath, RC, "SetMute", "InstanceID", "0", "Channel", "Master", "DesiredMute", v);
        }

        public static void SnapshotGroupVolume(string coordIp) { Call(coordIp, GRCPath, GRC, "SnapshotGroupVolume", "InstanceID", "0"); }

        public static int GetGroupVolumeFresh(string coordIp)
        {
            SnapshotGroupVolume(coordIp);
            return int.Parse(Child(Call(coordIp, GRCPath, GRC, "GetGroupVolume", "InstanceID", "0"), "CurrentVolume"));
        }

        public static void SetGroupVolume(string coordIp, int v)
        {
            Call(coordIp, GRCPath, GRC, "SetGroupVolume", "InstanceID", "0", "DesiredVolume", v.ToString());
        }

        // Link every speaker into one group. The group follows whatever is already playing;
        // if nothing is, a regular speaker leads rather than a soundbar.
        public static void JoinAll()
        {
            SonosState st = FetchTopology();
            List<Speaker> all = st.Groups.SelectMany(g => g.Members).ToList();
            if (all.Count < 2) return;
            Speaker target = null;
            foreach (Group g in st.Groups)
            {
                try
                {
                    string s = GetTransportState(g.Coordinator.Ip);
                    if (s == "PLAYING" || s == "TRANSITIONING") { target = g.Coordinator; break; }
                }
                catch { }
            }
            if (target == null)
                target = st.Groups.Select(g => g.Coordinator).OrderBy(c => c.IsHomeTheater).ThenBy(c => c.Name).First();
            Group tg = st.Groups.First(g => g.Coordinator.Uuid == target.Uuid);
            foreach (Speaker m in all)
            {
                if (tg.Members.Any(x => x.Uuid == m.Uuid)) continue;
                Call(m.Ip, AVPath, AV, "SetAVTransportURI", "InstanceID", "0", "CurrentURI", "x-rincon:" + target.Uuid, "CurrentURIMetaData", "");
            }
        }

        public static void SplitAll()
        {
            foreach (Group g in FetchTopology().Groups)
                foreach (Speaker m in g.Members)
                    if (m.Uuid != g.Coordinator.Uuid)
                        Call(m.Ip, AVPath, AV, "BecomeCoordinatorOfStandaloneGroup", "InstanceID", "0");
        }
    }

    // ================================================================== plumbing

    // One background thread runs every speaker command in order, so the UI thread never blocks.
    class Worker
    {
        readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();

        public Worker()
        {
            var t = new Thread(() =>
            {
                foreach (Action a in queue.GetConsumingEnumerable())
                {
                    try { a(); } catch { }
                }
            });
            t.IsBackground = true;
            t.Name = "Sonos worker";
            t.Start();
        }

        public void Post(Action a) { queue.Add(a); }
    }

    // Album art thumbnails, fetched off the UI thread and cached by URL.
    static class Art
    {
        static readonly Dictionary<string, Image> cache = new Dictionary<string, Image>();
        static readonly HashSet<string> loading = new HashSet<string>();
        static readonly object gate = new object();

        public static Image Get(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            lock (gate) { Image img; return cache.TryGetValue(url, out img) ? img : null; }
        }

        public static void Fetch(string url, int size, Action done)
        {
            if (string.IsNullOrEmpty(url)) return;
            lock (gate)
            {
                if (cache.ContainsKey(url) || loading.Contains(url)) return;
                loading.Add(url);
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                Image thumb = null;
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Timeout = 4000;
                    req.ReadWriteTimeout = 4000;
                    if (url.Contains(":1400/")) req.Proxy = null; // speaker on the LAN
                    using (WebResponse resp = req.GetResponse())
                    using (Stream s = resp.GetResponseStream())
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        ms.Position = 0;
                        using (Image src = Image.FromStream(ms)) thumb = Thumbnail(src, size);
                    }
                }
                catch { }
                lock (gate)
                {
                    loading.Remove(url);
                    if (cache.Count > 40) cache.Clear();
                    cache[url] = thumb; // null = failed, don't retry this track
                }
                done();
            });
        }

        static Image Thumbnail(Image src, int size)
        {
            var bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                int s = Math.Min(src.Width, src.Height);
                g.DrawImage(src, new Rectangle(0, 0, size, size), new Rectangle((src.Width - s) / 2, (src.Height - s) / 2, s, s), GraphicsUnit.Pixel);
            }
            return bmp;
        }
    }

    // Plain-text log next to the exe (sonos-tray.log). Rolls over to sonos-tray.log.old at 512 KB.
    static class Log
    {
        static readonly string LogPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "sonos-tray.log");
        static readonly object gate = new object();

        public static void Write(string message)
        {
            try
            {
                lock (gate)
                {
                    var fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > 512 * 1024)
                    {
                        string old = LogPath + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(LogPath, old);
                    }
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + "\r\n");
                }
            }
            catch { }
        }
    }

    static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", ValueName = "SonosTray";

        public static bool Enabled
        {
            get
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(ValueName) != null;
            }
        }

        public static void Set(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue(ValueName, false);
            }
        }
    }

    // ================================================================== look & feel

    static class Ui
    {
        public static float Scale = 1f;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        public static int Px(float v) { return (int)Math.Round(v * Scale); }

        public static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRounded(Graphics g, Color c, RectangleF r, float rad)
        {
            using (GraphicsPath p = Rounded(r, rad))
            using (var b = new SolidBrush(c))
                g.FillPath(b, p);
        }

        public static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        // Windows 11: rounded corners + a 1px border drawn by the compositor (ignored on Windows 10).
        public static void StyleWindow(IntPtr hwnd, Color border)
        {
            int round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, 4);
            int c = border.R | (border.G << 8) | (border.B << 16);
            DwmSetWindowAttribute(hwnd, 34, ref c, 4);
        }

        // Icons are drawn with greyscale smoothing; ClearType gives icon glyphs colored fringes.
        public static void DrawGlyph(Graphics g, string glyph, Font font, Rectangle r, Color color)
        {
            // Restore the hint afterwards: TextRenderer picks it up too, and greyscale makes normal text look blurry.
            System.Drawing.Text.TextRenderingHint old = g.TextRenderingHint;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (var b = new SolidBrush(color))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap | StringFormatFlags.NoClip))
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(glyph, font, b, new RectangleF(r.X, r.Y + 0.5f, r.Width, r.Height), sf);
            }
            g.TextRenderingHint = old;
        }

        public const TextFormatFlags Center =TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                                              TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
    }

    static class Theme
    {
        public static bool Dark;
        public static Color Bg, Card, CardBorder, ControlFill, ControlBorder, Text, Sub, Faint, Disabled, Hover, Pressed;
        public static Color Accent, OnAccent, Rail, ThumbFill, ThumbBorder, ArtFill, MenuBg, MenuHover, Line, FlyoutBorder;
        public static Font FNormal, FSemi, FTitle, FSmall, FIcon, FIconSmall, FIconLarge;

        static Color C(int r, int g, int b) { return Color.FromArgb(r, g, b); }

        static int ReadDword(string key, string name, int fallback)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(key))
                {
                    object v = k == null ? null : k.GetValue(name);
                    return v is int ? (int)v : fallback;
                }
            }
            catch { return fallback; }
        }

        // Windows keeps a palette of 7 accent shades; dark UI uses a light shade, light UI a dark one.
        static Color ReadAccent(int index, Color fallback)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent"))
                {
                    var pal = k == null ? null : k.GetValue("AccentPalette") as byte[];
                    if (pal != null && pal.Length >= 32) return C(pal[index * 4], pal[index * 4 + 1], pal[index * 4 + 2]);
                }
            }
            catch { }
            return fallback;
        }

        public static bool SystemDark
        {
            get { return ReadDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) == 0; }
        }

        public static void Load(bool? forceDark)
        {
            Dark = forceDark.HasValue ? forceDark.Value : SystemDark;
            if (Dark)
            {
                Bg = C(32, 32, 32); Card = C(43, 43, 43); CardBorder = C(29, 29, 29);
                ControlFill = C(45, 45, 45); ControlBorder = C(58, 58, 58);
                Text = C(255, 255, 255); Sub = C(200, 200, 200); Faint = C(150, 150, 150); Disabled = C(92, 92, 92);
                Hover = C(55, 55, 55); Pressed = C(48, 48, 48);
                Accent = ReadAccent(1, C(76, 194, 255)); OnAccent = C(0, 0, 0);
                Rail = C(130, 130, 130); ThumbFill = C(69, 69, 69); ThumbBorder = C(82, 82, 82); ArtFill = C(58, 58, 58);
                MenuBg = C(44, 44, 44); MenuHover = C(61, 61, 61); Line = C(62, 62, 62); FlyoutBorder = C(66, 66, 66);
            }
            else
            {
                Bg = C(243, 243, 243); Card = C(251, 251, 251); CardBorder = C(229, 229, 229);
                ControlFill = C(251, 251, 251); ControlBorder = C(222, 222, 222);
                Text = C(27, 27, 27); Sub = C(92, 92, 92); Faint = C(120, 120, 120); Disabled = C(180, 180, 180);
                Hover = C(240, 240, 240); Pressed = C(245, 245, 245);
                Accent = ReadAccent(4, C(0, 95, 184)); OnAccent = C(255, 255, 255);
                Rail = C(150, 150, 150); ThumbFill = C(255, 255, 255); ThumbBorder = C(214, 214, 214); ArtFill = C(232, 232, 232);
                MenuBg = C(249, 249, 249); MenuHover = C(234, 234, 234); Line = C(229, 229, 229); FlyoutBorder = C(214, 214, 214);
            }

            if (FNormal == null)
            {
                var installed = new HashSet<string>(FontFamily.Families.Select(f => f.Name));
                Func<string, string, string> pick = (a, b) => installed.Contains(a) ? a : b;
                string icons = pick("Segoe Fluent Icons", "Segoe MDL2 Assets");
                FNormal = new Font("Segoe UI", 9.5f);
                FSemi = new Font("Segoe UI Semibold", 10f);
                FTitle = new Font("Segoe UI Semibold", 12.5f);
                FSmall = new Font("Segoe UI", 8.5f);
                FIcon = new Font(icons, 11.5f);
                FIconSmall = new Font(icons, 9f);
                FIconLarge = new Font(icons, 17f);
            }
        }
    }

    static class Glyphs
    {
        public const string Play = "\uE768", Pause = "\uE769", Prev = "\uE892", Next = "\uE893", More = "\uE712", Link = "\uE71B";
        public const string Music = "\uE8D6", Tv = "\uE7F4", Muted = "\uE74F", Check = "\uE73E", Bluetooth = "\uE702";

        public static string ForSource(string source)
        {
            return source == "tv" ? Tv : source == "pc" ? Bluetooth : Music;
        }

        public static string Volume(bool muted, int v)
        {
            if (muted) return Muted;
            if (v <= 0) return "\uE992";
            if (v < 34) return "\uE993";
            if (v < 67) return "\uE994";
            return "\uE995";
        }
    }

    static class Icons
    {
        // Monochrome outline speaker, like the other notification-area icons. White on a dark taskbar, black on light.
        public static Icon Tray()
        {
            int size = SystemInformation.SmallIconSize.Width;
            Color c = Theme.SystemDark ? Color.White : Color.Black;
            using (var bmp = new Bitmap(size, size))
            {
                // Drawn on a 16-unit grid with 1px lines on half-pixel positions, so it stays crisp at 100%.
                float s = size / 16f, w = Math.Max(1f, (float)Math.Round(s));
                Func<float, float> at = v => (float)Math.Round(v * s) + (w % 2 == 1 ? 0.5f : 0f);
                using (Graphics g = Graphics.FromImage(bmp))
                using (var pen = new Pen(c, w))
                using (var brush = new SolidBrush(c))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.None;
                    float left = at(3), top = at(1), right = at(12), bottom = at(14);
                    using (GraphicsPath body = Ui.Rounded(new RectangleF(left, top, right - left, bottom - top), 2.5f * s))
                        g.DrawPath(pen, body);
                    float cx = (left + right) / 2, cy = at(9.5f) - 0.5f, cr = 2.6f * s;
                    g.DrawEllipse(pen, cx - cr, cy - cr, cr * 2, cr * 2);
                    float tr = 1.1f * s;
                    g.FillEllipse(brush, cx - tr, at(4) - 0.5f - tr, tr * 2, tr * 2);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    // ================================================================== PC audio over Bluetooth
    //
    // Uses three Windows mechanisms:
    //  - the Core Audio API (MMDevice) to find the speaker's Bluetooth audio output and its state;
    //  - the Bluetooth audio driver's "one-shot reconnect / disconnect" request (KSPROPSETID_BtAudio),
    //    which is what the Connect / Disconnect buttons in Windows' Bluetooth settings do;
    //  - IPolicyConfig, the (undocumented but long-stable) interface the Windows sound settings use to
    //    change the default output device.
    // The speaker has to be paired with the PC once, in Windows' Bluetooth settings.

    class PcAudioInfo
    {
        public string EndpointId, Name, DriverId;
        public bool Connected, IsDefault;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropKey { public Guid FormatId; public int PropertyId; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant { [FieldOffset(0)] public ushort VarType; [FieldOffset(8)] public IntPtr Pointer; }

    [StructLayout(LayoutKind.Sequential)]
    struct KsPropertyRequest { public Guid Set; public uint Id; public uint Flags; }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class PolicyConfigClientCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropKey key);
        [PreserveSig] int GetValue(ref PropKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IConnector connector);
        [PreserveSig] int GetSubunitCount(out uint count);
        [PreserveSig] int GetSubunit(uint index, out IntPtr subunit);
        [PreserveSig] int GetPartById(uint id, out IntPtr part);
        [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSignalPath(IntPtr from, IntPtr to, int rejectMixedPaths, out IntPtr parts);
    }

    [ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IConnector
    {
        [PreserveSig] int GetConnectorType(out int type);
        [PreserveSig] int GetDataFlow(out int flow);
        [PreserveSig] int ConnectTo(IntPtr other);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected(out int connected);
        [PreserveSig] int GetConnectedTo(out IntPtr other);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    // Audio sessions: used to see which apps are still playing on an output.
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
    }

    // IAudioSessionControl2, with the IAudioSessionControl methods first to keep the vtable order.
    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid param);
        [PreserveSig] int SetGroupingParam(IntPtr param, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KsPropertyRequest property, uint propertyLength, IntPtr data, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsMethod(IntPtr method, uint methodLength, IntPtr data, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsEvent(IntPtr evt, uint eventLength, IntPtr data, uint dataLength, out uint bytesReturned);
    }

    // Only SetDefaultEndpoint is used; the methods before it are declared to keep the vtable order.
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
        [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
        [PreserveSig] int SetEndpointVisibility(IntPtr a, int b);
    }

    static class PcAudio
    {
        const int Render = 0, StateActive = 1, StateMaskAll = 0xF;
        const uint ClsCtxAll = 0x17, ReconnectId = 0, DisconnectId = 1, KsTypeGet = 1;
        static readonly Guid TopologyIid = new Guid("2A07407E-6497-4A18-9787-32F79BD0D98F");
        static readonly Guid KsControlIid = new Guid("28F54685-06FD-11D2-B27A-00A0C9223196");
        static readonly Guid BtAudioSet = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
        static readonly Guid FriendlyNameFmt = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
        // The outputs that were the default before connecting, put back on disconnect (one line per role).
        static readonly string RestorePath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "pc-audio-restore.txt");

        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant pvar);

        static IMMDeviceEnumerator Enumerator() { return (IMMDeviceEnumerator)new MMDeviceEnumeratorCom(); }

        static string FriendlyName(IMMDevice d)
        {
            IPropertyStore props;
            if (d.OpenPropertyStore(0, out props) != 0 || props == null) return "";
            var key = new PropKey { FormatId = FriendlyNameFmt, PropertyId = 14 };
            PropVariant v;
            if (props.GetValue(ref key, out v) != 0) return "";
            string s = v.VarType == 31 ? Marshal.PtrToStringUni(v.Pointer) : ""; // VT_LPWSTR
            PropVariantClear(ref v);
            return s ?? "";
        }

        // The driver device an audio output is wired to (for Bluetooth outputs, the Bluetooth audio driver).
        static string ConnectedDeviceId(IMMDevice d)
        {
            object o;
            Guid iid = TopologyIid;
            if (d.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out o) != 0 || o == null) return null;
            var topology = (IDeviceTopology)o;
            uint n;
            IConnector c;
            string id;
            if (topology.GetConnectorCount(out n) != 0 || n == 0) return null;
            if (topology.GetConnector(0, out c) != 0 || c == null) return null;
            if (c.GetDeviceIdConnectedTo(out id) != 0) return null;
            return id;
        }

        static bool IsBluetooth(string driverId)
        {
            return driverId != null && driverId.IndexOf("BTH", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static string DefaultId(IMMDeviceEnumerator en, int role)
        {
            IMMDevice d;
            string id;
            if (en.GetDefaultAudioEndpoint(Render, role, out d) != 0 || d == null) return null;
            return d.GetId(out id) == 0 ? id : null;
        }

        static uint State(IMMDeviceEnumerator en, string id)
        {
            IMMDevice d;
            uint s;
            if (en.GetDevice(id, out d) != 0 || d == null) return 0;
            return d.GetState(out s) == 0 ? s : 0;
        }

        static IEnumerable<IMMDevice> RenderDevices(IMMDeviceEnumerator en)
        {
            IMMDeviceCollection col;
            uint count;
            if (en.EnumAudioEndpoints(Render, StateMaskAll, out col) != 0 || col == null) yield break;
            if (col.GetCount(out count) != 0) yield break;
            for (uint i = 0; i < count; i++)
            {
                IMMDevice d;
                if (col.Item(i, out d) == 0 && d != null) yield return d;
            }
        }

        // Bluetooth audio outputs of Sonos speakers that are paired with this PC.
        public static List<PcAudioInfo> FindSonos()
        {
            var list = new List<PcAudioInfo>();
            IMMDeviceEnumerator en = Enumerator();
            string def = DefaultId(en, 1);
            foreach (IMMDevice d in RenderDevices(en))
            {
                string name = FriendlyName(d);
                if (name.IndexOf("SONOS", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string driver = ConnectedDeviceId(d);
                if (!IsBluetooth(driver)) continue;
                string id;
                uint state;
                d.GetId(out id);
                d.GetState(out state);
                list.Add(new PcAudioInfo { EndpointId = id, Name = name, DriverId = driver, Connected = state == StateActive, IsDefault = id == def });
            }
            return list;
        }

        // Matches by hardware address: a Sonos ID is "RINCON_<address>01400", and the Bluetooth driver's ID
        // contains the same address. Falls back to the name Windows gives a paired Sonos:
        // "<Room> (SONOS xxxx)", with the output called "Speakers (<Room> (SONOS xxxx))".
        public static void Attach(SonosState st)
        {
            List<PcAudioInfo> outputs = FindSonos();
            foreach (Group g in st.Groups)
            {
                foreach (Speaker m in g.Members)
                {
                    string address = m.Uuid.StartsWith("RINCON_") && m.Uuid.Length >= 19 ? m.Uuid.Substring(7, 12) : null;
                    PcAudioInfo pa = outputs.FirstOrDefault(o =>
                        address != null && o.DriverId.IndexOf(address, StringComparison.OrdinalIgnoreCase) >= 0) ??
                        outputs.FirstOrDefault(o =>
                        o.Name.IndexOf("(" + m.Name + " (SONOS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        o.Name.StartsWith(m.Name + " (SONOS", StringComparison.OrdinalIgnoreCase));
                    if (pa == null) continue;
                    st.PcAudio[m.Uuid] = pa;
                    if (pa.Connected && m.Uuid == g.Coordinator.Uuid) g.PcAudio = true;
                }
            }
        }

        public static bool IsConnected(string endpointId) { return State(Enumerator(), endpointId) == StateActive; }

        static string StateName(uint s)
        {
            switch (s)
            {
                case 1: return "active";
                case 2: return "disabled";
                case 4: return "not present";
                case 8: return "unplugged (disconnected)";
                default: return "unknown (" + s + ")";
            }
        }

        static string Hr(int hr) { return "0x" + hr.ToString("X8"); }

        // Polls until the output is (or is no longer) active. Returns true if it got there in time.
        static bool WaitFor(IMMDeviceEnumerator en, string endpointId, bool active, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while ((State(en, endpointId) == StateActive) != active)
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                Thread.Sleep(200);
            }
            Log.Write("PC audio:   output became " + (active ? "active" : "inactive") + " after " + sw.ElapsedMilliseconds + " ms");
            return true;
        }

        public static void Connect(string endpointId)
        {
            IMMDeviceEnumerator en = Enumerator();
            string[] previous = new[] { 0, 1, 2 }.Select(role => DefaultId(en, role) ?? "").ToArray();
            Log.Write("PC audio: connect. Speaker output is " + StateName(State(en, endpointId)) +
                      "; current default outputs (console/multimedia/communications): " + string.Join(" / ", previous));
            if (!previous.Contains(endpointId)) File.WriteAllLines(RestorePath, previous);

            if (State(en, endpointId) != StateActive)
            {
                SendBluetoothRequest(en, endpointId, ReconnectId, "reconnect");
                if (!WaitFor(en, endpointId, true, 15000))
                    throw new Exception("The speaker didn't connect over Bluetooth. Is it switched on and not connected to another device?");
            }
            SetDefault(endpointId);
        }

        public static void Disconnect(string endpointId)
        {
            IMMDeviceEnumerator en = Enumerator();
            Log.Write("PC audio: disconnect. Speaker output is " + StateName(State(en, endpointId)));
            if (File.Exists(RestorePath))
            {
                string[] previous = File.ReadAllLines(RestorePath);
                var policy = (IPolicyConfig)new PolicyConfigClientCom();
                for (int role = 0; role < 3 && role < previous.Length; role++)
                {
                    string id = previous[role];
                    if (id.Length == 0 || id == endpointId) continue;
                    if (State(en, id) != StateActive) { Log.Write("PC audio:   previous output for role " + role + " is no longer available: " + id); continue; }
                    Log.Write("PC audio:   restore default for role " + role + " -> " + id + ": " + Hr(policy.SetDefaultEndpoint(id, role)));
                }
                try { File.Delete(RestorePath); } catch { }
            }
            else Log.Write("PC audio:   no saved previous output; Windows will pick one");

            // Apps that were playing move to the restored output a moment later. Disconnecting while a
            // stream is still open on the speaker makes the driver stall for ~10 s and then ignore the request.
            WaitForStreamsToLeave(en, endpointId, 3000);

            // Ask the driver to disconnect; if the output is still up after a while, ask once more.
            int[] waits = { 4000, 8000 };
            for (int attempt = 1; attempt <= waits.Length; attempt++)
            {
                SendBluetoothRequest(en, endpointId, DisconnectId, "disconnect (attempt " + attempt + ")");
                if (WaitFor(en, endpointId, false, waits[attempt - 1])) return;
                Log.Write("PC audio:   still connected after " + waits[attempt - 1] / 1000 + " s");
                WaitForStreamsToLeave(en, endpointId, 2000);
            }
            throw new Exception("Windows didn't disconnect the speaker. You can disconnect it in Settings > Bluetooth & devices.");
        }

        // Process IDs of the apps with an active (playing) audio stream on an output.
        static List<uint> PlayingApps(IMMDeviceEnumerator en, string endpointId)
        {
            var pids = new List<uint>();
            IMMDevice d;
            if (en.GetDevice(endpointId, out d) != 0 || d == null) return pids;
            object o;
            Guid iid = typeof(IAudioSessionManager2).GUID;
            if (d.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out o) != 0 || o == null) return pids;
            IAudioSessionEnumerator sessions;
            int count;
            if (((IAudioSessionManager2)o).GetSessionEnumerator(out sessions) != 0 || sessions == null) return pids;
            if (sessions.GetCount(out count) != 0) return pids;
            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl2 s;
                int state;
                uint pid;
                if (sessions.GetSession(i, out s) != 0 || s == null) continue;
                if (s.GetState(out state) != 0 || state != 1) continue; // AudioSessionStateActive
                pids.Add(s.GetProcessId(out pid) == 0 ? pid : 0);
            }
            return pids;
        }

        static string AppNames(List<uint> pids)
        {
            return string.Join(", ", pids.Select(pid =>
            {
                try { return Process.GetProcessById((int)pid).ProcessName + " (" + pid + ")"; }
                catch { return pid.ToString(); }
            }));
        }

        static void WaitForStreamsToLeave(IMMDeviceEnumerator en, string endpointId, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            List<uint> playing;
            try { playing = PlayingApps(en, endpointId); }
            catch (Exception ex) { Log.Write("PC audio:   couldn't list audio streams: " + ex.Message); return; }
            if (playing.Count == 0) { Log.Write("PC audio:   nothing playing on the speaker"); return; }
            Log.Write("PC audio:   still playing on the speaker: " + AppNames(playing));
            while (playing.Count > 0 && sw.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(100);
                try { playing = PlayingApps(en, endpointId); } catch { break; }
            }
            Log.Write(playing.Count == 0
                ? "PC audio:   streams moved off the speaker after " + sw.ElapsedMilliseconds + " ms"
                : "PC audio:   after " + sw.ElapsedMilliseconds + " ms still playing on the speaker: " + AppNames(playing) + "; disconnecting anyway");
        }

        static void SetDefault(string endpointId)
        {
            var policy = (IPolicyConfig)new PolicyConfigClientCom();
            for (int role = 0; role < 3; role++) // console, multimedia, communications
                Log.Write("PC audio:   set default for role " + role + ": " + Hr(policy.SetDefaultEndpoint(endpointId, role)));
        }

        static void SendBluetoothRequest(IMMDeviceEnumerator en, string endpointId, uint request, string label)
        {
            IMMDevice output, driver;
            if (en.GetDevice(endpointId, out output) != 0 || output == null) throw new Exception("Couldn't find the speaker's audio output.");
            string driverId = ConnectedDeviceId(output);
            if (!IsBluetooth(driverId)) throw new Exception("That audio output isn't a Bluetooth speaker.");
            if (en.GetDevice(driverId, out driver) != 0 || driver == null) throw new Exception("Couldn't open the Bluetooth audio driver.");
            object o;
            Guid iid = KsControlIid;
            if (driver.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out o) != 0 || o == null) throw new Exception("Couldn't talk to the Bluetooth audio driver.");
            var request_ = new KsPropertyRequest { Set = BtAudioSet, Id = request, Flags = KsTypeGet };
            uint returned;
            // The result code isn't reliable for these one-shot requests; callers check the device state instead.
            var sw = Stopwatch.StartNew();
            int hr = ((IKsControl)o).KsProperty(ref request_, (uint)Marshal.SizeOf(typeof(KsPropertyRequest)), IntPtr.Zero, 0, out returned);
            Log.Write("PC audio:   Bluetooth " + label + " request sent to " + driverId + ": " + Hr(hr) + ", driver took " + sw.ElapsedMilliseconds + " ms");
        }

        // Diagnostics: every audio output with its state and driver, read-only.
        public static string Describe()
        {
            var sb = new StringBuilder();
            IMMDeviceEnumerator en = Enumerator();
            sb.AppendLine("default (multimedia): " + DefaultId(en, 1));
            foreach (IMMDevice d in RenderDevices(en))
            {
                string id;
                uint state;
                d.GetId(out id);
                d.GetState(out state);
                string driver = ConnectedDeviceId(d);
                string playing = state == StateActive ? AppNames(PlayingApps(en, id)) : "";
                sb.AppendLine(FriendlyName(d) + " | state=" + state + " | bluetooth=" + IsBluetooth(driver) + " | playing=" + playing + " | id=" + id + " | driver=" + driver);
            }
            return sb.ToString();
        }
    }

    // ================================================================== custom controls

    class Card : Panel
    {
        public Card()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Theme.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (GraphicsPath p = Ui.Rounded(r, Ui.Px(7)))
            using (var b = new SolidBrush(Theme.Card))
            using (var pen = new Pen(Theme.CardBorder))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
        }
    }

    class GlyphButton : Control
    {
        public string Glyph = "", Caption = "";
        public bool Primary, Bordered;
        public bool Static; // just an icon: no hover, no hand cursor
        public Color GlyphColor = Color.Empty;
        public Font CaptionFont;
        public Color CaptionColor = Color.Empty;
        public Font GlyphFont;
        bool hover, down;

        public GlyphButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Cursor = Cursors.Hand;
        }

        public void SetGlyph(string glyph)
        {
            if (Glyph == glyph) return;
            Glyph = glyph;
            Invalidate();
        }

        public void SetCaption(string caption) { Caption = caption; Invalidate(); }

        protected override void OnMouseEnter(EventArgs e) { hover = !Static; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left && !Static) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled && !Static ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Static && Cursor != Cursors.Default) Cursor = Cursors.Default;
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            float rad = Ui.Px(5);

            Color fill = Color.Empty;
            if (Primary)
                fill = !Enabled ? Theme.Disabled : down ? Ui.Mix(Theme.Accent, Theme.Bg, 0.2f) : hover ? Ui.Mix(Theme.Accent, Theme.Text, 0.1f) : Theme.Accent;
            else if (Enabled && down) fill = Theme.Pressed;
            else if (Enabled && hover) fill = Theme.Hover;
            else if (Bordered) fill = Theme.ControlFill;
            if (!fill.IsEmpty) Ui.FillRounded(g, fill, r, rad);
            if (Bordered && !Primary)
                using (GraphicsPath p = Ui.Rounded(r, rad))
                using (var pen = new Pen(Theme.ControlBorder))
                    g.DrawPath(pen, p);

            Color fg = !Enabled ? Theme.Disabled : Primary ? Theme.OnAccent : !GlyphColor.IsEmpty ? GlyphColor : Theme.Text;
            Font gf = GlyphFont ?? Theme.FIcon;
            if (Caption.Length == 0)
            {
                Ui.DrawGlyph(g, Glyph, gf, ClientRectangle, fg);
                return;
            }
            // Icon + caption: regular-weight text like Windows 11 buttons, icon a step quieter than the text.
            Size gs = Glyph.Length > 0 ? TextRenderer.MeasureText(g, Glyph, Theme.FIconSmall, Size.Empty, TextFormatFlags.NoPadding) : Size.Empty;
            Font cf = CaptionFont ?? Theme.FNormal;
            Color cc = Enabled && !CaptionColor.IsEmpty ? CaptionColor : fg;
            Size cs = TextRenderer.MeasureText(g, Caption, cf, Size.Empty, TextFormatFlags.NoPadding);
            int gap = Glyph.Length > 0 ? Ui.Px(8) : 0;
            int x = (Width - gs.Width - gap - cs.Width) / 2;
            Color back = fill.IsEmpty ? BackColor : fill;
            if (Glyph.Length > 0) Ui.DrawGlyph(g, Glyph, Theme.FIconSmall, new Rectangle(x, 0, gs.Width, Height), Enabled && !Primary ? Theme.Sub : fg);
            TextRenderer.DrawText(g, Caption, cf, new Rectangle(x + gs.Width + gap, 0, cs.Width + 2, Height), cc, back, Ui.Center);
        }
    }

    // Windows 11 style on/off switch.
    class ToggleSwitch : Control
    {
        bool on, hover;

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Cursor = Cursors.Hand;
        }

        public bool On
        {
            get { return on; }
            set { if (on != value) { on = value; Invalidate(); } }
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            float rad = r.Height / 2, cy = Height / 2f;
            if (on)
            {
                Color fill = !Enabled ? Ui.Mix(Theme.Accent, Theme.Card, 0.5f) : hover ? Ui.Mix(Theme.Accent, Theme.Text, 0.1f) : Theme.Accent;
                Ui.FillRounded(g, fill, r, rad);
                float kr = (Height - Ui.Px(9)) / 2f, cx = Width - Height / 2f;
                using (var b = new SolidBrush(Theme.OnAccent)) g.FillEllipse(b, cx - kr, cy - kr, kr * 2, kr * 2);
            }
            else
            {
                Color line = Enabled ? Theme.Sub : Theme.Disabled;
                if (hover && Enabled) Ui.FillRounded(g, Theme.Hover, r, rad);
                using (GraphicsPath p = Ui.Rounded(r, rad))
                using (var pen = new Pen(line))
                    g.DrawPath(pen, p);
                float kr = (Height - Ui.Px(11)) / 2f, cx = Height / 2f;
                using (var b = new SolidBrush(line)) g.FillEllipse(b, cx - kr, cy - kr, kr * 2, kr * 2);
            }
        }
    }

    // Windows 11 style slider: thin rail, accent fill, round thumb whose dot grows on hover and shrinks while dragging.
    class VolumeSlider : Control
    {
        int value;
        bool hover, dragging, muted;
        DateTime lastWheel = DateTime.MinValue;
        public event EventHandler UserChanged, InteractionStarted;

        public VolumeSlider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Cursor = Cursors.Hand;
        }

        public int Value
        {
            get { return value; }
            set { int v = Math.Max(0, Math.Min(100, value)); if (v != this.value) { this.value = v; Invalidate(); } }
        }

        public bool Muted
        {
            get { return muted; }
            set { if (muted != value) { muted = value; Invalidate(); } }
        }

        int ThumbR { get { return Ui.Px(10); } }

        void SetFromUser(int v)
        {
            v = Math.Max(0, Math.Min(100, v));
            if (v == value) return;
            value = v;
            Invalidate();
            if (UserChanged != null) UserChanged(this, EventArgs.Empty);
        }

        void Started() { if (InteractionStarted != null) InteractionStarted(this, EventArgs.Empty); }

        int ValueAt(int x)
        {
            int l = ThumbR, r = Width - ThumbR;
            return (int)Math.Round((x - l) * 100.0 / Math.Max(1, r - l));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Focus();
                dragging = true;
                Capture = true;
                Started();
                SetFromUser(ValueAt(e.X));
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging) SetFromUser(ValueAt(e.X));
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            dragging = false;
            Capture = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if ((DateTime.Now - lastWheel).TotalMilliseconds > 1000) Started();
            lastWheel = DateTime.Now;
            SetFromUser(value + (e.Delta > 0 ? 2 : -2));
            var he = e as HandledMouseEventArgs;
            if (he != null) he.Handled = true;
            base.OnMouseWheel(e);
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int step = 0;
            switch (e.KeyCode)
            {
                case Keys.Left: case Keys.Down: step = -2; break;
                case Keys.Right: case Keys.Up: step = 2; break;
                case Keys.PageDown: step = -10; break;
                case Keys.PageUp: step = 10; break;
                case Keys.Home: step = -100; break;
                case Keys.End: step = 100; break;
            }
            if (step != 0) { Started(); SetFromUser(value + step); e.Handled = true; }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cy = Height / 2f, l = ThumbR, r = Width - ThumbR, th = Ui.Px(4);
            float x = l + (r - l) * value / 100f;
            Color fill = muted ? Theme.Faint : Theme.Accent;

            Ui.FillRounded(g, Theme.Rail, new RectangleF(l - th / 2, cy - th / 2, r - l + th, th), th / 2);
            if (x > l) Ui.FillRounded(g, fill, new RectangleF(l - th / 2, cy - th / 2, x - l + th, th), th / 2);

            float tr = ThumbR - 0.5f;
            using (var b = new SolidBrush(Theme.ThumbFill)) g.FillEllipse(b, x - tr, cy - tr, tr * 2, tr * 2);
            using (var pen = new Pen(Theme.ThumbBorder)) g.DrawEllipse(pen, x - tr, cy - tr, tr * 2, tr * 2);
            float dot = dragging ? Ui.Px(4.5f) : hover ? Ui.Px(7f) : Ui.Px(5.5f);
            using (var b = new SolidBrush(fill)) g.FillEllipse(b, x - dot, cy - dot, dot * 2, dot * 2);
        }
    }

    class ArtBox : Control
    {
        Image image;
        string glyph = Glyphs.Music;

        public ArtBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void Set(Image img, string fallbackGlyph)
        {
            if (image == img && glyph == fallbackGlyph) return;
            image = img;
            glyph = fallbackGlyph;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0, 0, Width, Height);
            using (GraphicsPath p = Ui.Rounded(r, Ui.Px(5)))
            {
                if (image != null)
                {
                    using (var tb = new TextureBrush(image, WrapMode.Clamp))
                    {
                        tb.ScaleTransform((float)Width / image.Width, (float)Height / image.Height);
                        g.FillPath(tb, p);
                    }
                }
                else
                {
                    using (var b = new SolidBrush(Theme.ArtFill)) g.FillPath(b, p);
                    Ui.DrawGlyph(g, glyph, Theme.FIconLarge, ClientRectangle, Theme.Faint);
                }
            }
        }
    }

    class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Theme.MenuBg; } }
        public override Color ImageMarginGradientBegin { get { return Theme.MenuBg; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.MenuBg; } }
        public override Color ImageMarginGradientEnd { get { return Theme.MenuBg; } }
        public override Color MenuBorder { get { return Theme.FlyoutBorder; } }
        public override Color MenuItemBorder { get { return Theme.MenuHover; } }
        public override Color MenuItemSelected { get { return Theme.MenuHover; } }
        public override Color SeparatorDark { get { return Theme.Line; } }
        public override Color SeparatorLight { get { return Theme.Line; } }
    }

    class MenuRenderer : ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { } // the compositor draws a rounded border

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Ui.FillRounded(e.Graphics, Theme.MenuHover, new RectangleF(Ui.Px(4), 1, e.Item.Width - Ui.Px(8), e.Item.Height - 2), Ui.Px(4));
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Disabled;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Ui.DrawGlyph(e.Graphics, Glyphs.Check, Theme.FIconSmall, e.ImageRectangle, Theme.Text);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(Theme.Line)) e.Graphics.DrawLine(pen, Ui.Px(10), y, e.Item.Width - Ui.Px(10), y);
        }
    }

    // ================================================================== popup panel

    class SliderRow
    {
        public string Kind, Ip, CoordIp; // Kind: "group" or "speaker"
        public VolumeSlider Slider;
        public Label ValueLabel;
        public GlyphButton MuteButton;
        public bool Muted, DirectlyMoved;
        public DateTime LastTouched = DateTime.MinValue, MuteTouched = DateTime.MinValue;
        public string Key { get { return Kind + "|" + Ip; } }
    }

    class PcAudioView
    {
        public string EndpointId, SpeakerUuid, SpeakerName;
        public bool Named, Connected, Busy;
        public ToggleSwitch Toggle;
        public Label Label;
        public GlyphButton Icon;
    }

    class GroupView
    {
        public string CoordUuid, CoordIp, ArtUrl = "", Source = "none";
        public Label Title, Subtitle;
        public ArtBox Art;
        public GlyphButton Prev, Play, Next, Match;
        public bool Playing;
        public DateTime PlayTouched = DateTime.MinValue;
    }

    class PopupForm : Form
    {
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

        readonly TrayApp app;
        readonly List<SliderRow> rows = new List<SliderRow>();
        readonly List<GroupView> views = new List<GroupView>();
        readonly List<PcAudioView> pcViews = new List<PcAudioView>();
        readonly Dictionary<string, SliderRow> pending = new Dictionary<string, SliderRow>();
        readonly System.Windows.Forms.Timer animTimer;
        Label subtitle;
        string signature;
        bool suppress, rebuilding;
        volatile bool sending;
        // Speaker volumes when a group-slider drag started, per group (keyed by coordinator IP).
        readonly Dictionary<string, Dictionary<string, int>> baselines = new Dictionary<string, Dictionary<string, int>>();

        // True while the user is moving a slider or volume changes are still being sent.
        public bool IsInteracting
        {
            get { return pending.Count > 0 || sending || rows.Any(r => (DateTime.Now - r.LastTouched).TotalMilliseconds < 1500); }
        }
        DateTime animStart;
        int animFromY, animToY;
        public DateTime LastHide = DateTime.MinValue;

        public PopupForm(TrayApp app)
        {
            this.app = app;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            DoubleBuffered = true;
            BackColor = Theme.Bg;
            Font = Theme.FNormal;

            // Slider moves are collected and sent at most every 100 ms, so dragging doesn't flood the speakers.
            var flush = new System.Windows.Forms.Timer { Interval = 50 };
            flush.Tick += delegate { FlushPending(); };
            flush.Start();

            animTimer = new System.Windows.Forms.Timer { Interval = 10 };
            animTimer.Tick += delegate { Animate(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: keep out of Alt+Tab
                return cp;
            }
        }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        // Close only when the user really moved to something else: ignore focus changes caused by our own
        // rebuilds, and check a moment later which window actually ended up in front.
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (rebuilding) return;
            BeginInvoke((Action)delegate
            {
                if (rebuilding || !Visible) return;
                uint pid;
                GetWindowThreadProcessId(GetForegroundWindow(), out pid);
                if (pid == (uint)Process.GetCurrentProcess().Id) return; // still us (panel or its menu)
                HidePopup();
            });
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) HidePopup();
            base.OnKeyDown(e);
        }

        public void HidePopup()
        {
            if (!Visible) return;
            animTimer.Stop();
            Hide();
            LastHide = DateTime.Now;
        }

        // ---- showing

        Point TargetLocation(out int slideDir)
        {
            Screen sc = Screen.FromPoint(Cursor.Position);
            Rectangle b = sc.Bounds, wa = sc.WorkingArea;
            int m = Ui.Px(12);
            int x = wa.Right - Width - m, y = wa.Bottom - Height - m;
            slideDir = 1; // slide up from the taskbar
            if (wa.Top > b.Top) { y = wa.Top + m; slideDir = -1; }
            else if (wa.Left > b.Left) { x = wa.Left + m; }
            return new Point(x, y);
        }

        public void ShowNearTray()
        {
            int dir;
            Point target = TargetLocation(out dir);
            Ui.StyleWindow(Handle, Theme.FlyoutBorder);
            animToY = target.Y;
            animFromY = target.Y + dir * Ui.Px(14);
            Opacity = 0;
            Location = new Point(target.X, animFromY);
            Show();
            Activate();
            SetForegroundWindow(Handle);
            animStart = DateTime.Now;
            animTimer.Start();
        }

        void Animate()
        {
            double t = Math.Min(1.0, (DateTime.Now - animStart).TotalMilliseconds / 170.0);
            double ease = 1 - Math.Pow(1 - t, 3);
            Top = (int)Math.Round(animFromY + (animToY - animFromY) * ease);
            Opacity = Math.Min(1.0, t * 1.6);
            if (t >= 1) { animTimer.Stop(); Opacity = 1; }
        }

        void Reposition()
        {
            int dir;
            Point p = TargetLocation(out dir);
            animTimer.Stop();
            Opacity = 1;
            Location = p;
        }

        // ---- rendering

        public static string Subtitle(SonosState st)
        {
            if (st == null) return "Looking for speakers\u2026";
            int n = st.SpeakerCount;
            if (n == 0) return "No speakers found";
            if (n == 1) return "1 speaker";
            return n + " speakers \u00b7 " + (st.Groups.Count == 1 ? "linked" : "not linked");
        }

        public void ResetLayout() { signature = null; }

        public void Render(SonosState st)
        {
            string sig = st == null ? "<loading>" : "#" + st.Signature;
            if (sig != signature)
            {
                Build(st);
                signature = sig;
                if (Visible) Reposition();
            }
            else if (st != null)
            {
                UpdateValues(st);
            }
        }

        static Label MakeLabel(string text, Font font, Color color, Color back, Rectangle bounds)
        {
            return new Label
            {
                Text = text, Font = font, ForeColor = color, BackColor = back, AutoSize = false, Bounds = bounds,
                TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false, Margin = Padding.Empty,
            };
        }

        void Build(SonosState st)
        {
            suppress = true;
            rebuilding = true;
            bool wasActive = Visible && ActiveForm == this;
            // Move keyboard focus to the panel itself first: destroying the focused slider would
            // otherwise make Windows deactivate the panel, which closes it.
            ActiveControl = null;
            if (Visible) Focus();
            SuspendLayout();
            foreach (Control c in Controls.Cast<Control>().ToList()) { Controls.Remove(c); c.Dispose(); }
            rows.Clear();
            views.Clear();
            pcViews.Clear();
            pending.Clear();
            BackColor = Theme.Bg;

            int W = Ui.Px(348), pad = Ui.Px(12), inner = W - 2 * pad;
            int y = Ui.Px(12);

            Controls.Add(MakeLabel("Sonos", Theme.FTitle, Theme.Text, Theme.Bg, new Rectangle(pad + Ui.Px(4), y, inner - Ui.Px(48), Ui.Px(26))));
            subtitle = MakeLabel(Subtitle(st), Theme.FSmall, Theme.Sub, Theme.Bg, new Rectangle(pad + Ui.Px(4), y + Ui.Px(26), inner - Ui.Px(48), Ui.Px(18)));
            Controls.Add(subtitle);
            var more = new GlyphButton { Glyph = Glyphs.More, BackColor = Theme.Bg, Bounds = new Rectangle(W - pad - Ui.Px(36), y + Ui.Px(4), Ui.Px(36), Ui.Px(36)) };
            more.Click += delegate { if (app != null) app.Menu.Show(more, new Point(0, more.Height + Ui.Px(2))); };
            Controls.Add(more);
            y += Ui.Px(56);

            if (st != null && st.SpeakerCount == 0)
            {
                var hint = MakeLabel("Check that this PC is on the same network as your speakers, then choose \"Find speakers again\" from the \u2026 menu.",
                                     Theme.FNormal, Theme.Sub, Theme.Bg, new Rectangle(pad + Ui.Px(4), y, inner - Ui.Px(8), Ui.Px(56)));
                hint.TextAlign = ContentAlignment.TopLeft;
                hint.AutoEllipsis = false;
                Controls.Add(hint);
                y += Ui.Px(60);
            }

            if (st != null)
            {
                foreach (Group g in st.Groups)
                {
                    Card card = BuildCard(g, inner, st);
                    card.Location = new Point(pad, y);
                    Controls.Add(card);
                    y += card.Height + Ui.Px(8);
                }

                if (st.SpeakerCount > 1)
                {
                    bool linked = st.Groups.Count == 1;
                    y += Ui.Px(2);
                    var btn = new GlyphButton
                    {
                        Glyph = Glyphs.Link, Caption = linked ? "Unlink speakers" : "Link speakers",
                        Bordered = true, BackColor = Theme.Bg,
                        Bounds = new Rectangle(pad, y, inner, Ui.Px(34)),
                    };
                    btn.Click += delegate
                    {
                        if (app == null) return;
                        btn.Enabled = false;
                        btn.SetCaption(linked ? "Unlinking\u2026" : "Linking\u2026");
                        app.RunUserAction(linked ? (Action)Sonos.SplitAll : Sonos.JoinAll, true);
                    };
                    Controls.Add(btn);
                    y += Ui.Px(34);
                }
            }

            ClientSize = new Size(W, y + pad + Ui.Px(2));
            ResumeLayout();
            RefreshArt();
            UpdateMatchButtons();
            if (wasActive && ActiveForm != this) { Activate(); SetForegroundWindow(Handle); }
            rebuilding = false;
            suppress = false;
        }

        Card BuildCard(Group g, int w, SonosState st)
        {
            var card = new Card { Width = w };
            Color back = Theme.Card;
            int ip = Ui.Px(14), y = Ui.Px(10);

            var v = new GroupView { CoordUuid = g.Coordinator.Uuid, CoordIp = g.Coordinator.Ip, Playing = g.IsPlaying };
            int matchW = g.Members.Count > 1 ? Ui.Px(108) : 0;
            card.Controls.Add(MakeLabel(g.Name, Theme.FSmall, Theme.Faint, back, new Rectangle(ip, y, w - 2 * ip - matchW, Ui.Px(18))));
            if (g.Members.Count > 1)
            {
                // Shown only while the speakers in the group are at different volumes.
                v.Match = new GlyphButton
                {
                    Caption = "Match volumes", CaptionFont = Theme.FSmall, CaptionColor = Theme.Accent, BackColor = back, Visible = false,
                    Bounds = new Rectangle(w - ip - matchW + Ui.Px(8), y - Ui.Px(4), matchW, Ui.Px(26)),
                };
                v.Match.Click += delegate { MatchVolumes(v); };
                card.Controls.Add(v.Match);
            }
            y += Ui.Px(24);

            int art = Ui.Px(48), bs = Ui.Px(36);
            v.Art = new ArtBox { BackColor = back, Bounds = new Rectangle(ip, y, art, art) };
            card.Controls.Add(v.Art);

            int by = y + (art - bs) / 2;
            int nextX = w - ip - bs + Ui.Px(6), playX = nextX - bs, prevX = playX - bs;
            v.Prev = new GlyphButton { Glyph = Glyphs.Prev, GlyphFont = Theme.FIconSmall, BackColor = back, Bounds = new Rectangle(prevX, by, bs, bs) };
            v.Play = new GlyphButton { Glyph = Glyphs.Play, BackColor = back, Bounds = new Rectangle(playX, by, bs, bs) };
            v.Next = new GlyphButton { Glyph = Glyphs.Next, GlyphFont = Theme.FIconSmall, BackColor = back, Bounds = new Rectangle(nextX, by, bs, bs) };
            v.Prev.Click += delegate { Transport(v, "prev"); };
            v.Play.Click += delegate { Transport(v, "play"); };
            v.Next.Click += delegate { Transport(v, "next"); };
            card.Controls.Add(v.Prev);
            card.Controls.Add(v.Play);
            card.Controls.Add(v.Next);

            int tx = ip + art + Ui.Px(12), tw = prevX - tx - Ui.Px(4);
            v.Title = MakeLabel("", Theme.FSemi, Theme.Text, back, new Rectangle(tx, y + Ui.Px(4), tw, Ui.Px(21)));
            v.Subtitle = MakeLabel("", Theme.FSmall, Theme.Sub, back, new Rectangle(tx, y + Ui.Px(25), tw, Ui.Px(18)));
            card.Controls.Add(v.Title);
            card.Controls.Add(v.Subtitle);
            views.Add(v);
            ApplyNowPlaying(v, g, true);
            y += art + Ui.Px(10);

            if (g.Members.Count > 1)
            {
                AddSliderRow(card, null, "group", g.Coordinator.Ip, g.Coordinator.Ip, g.GroupVolume, g.GroupMuted, ref y, w);
                foreach (Speaker m in g.Members)
                    AddSliderRow(card, m.Name, "speaker", m.Ip, g.Coordinator.Ip, m.Volume, m.Muted, ref y, w);
            }
            else
            {
                Speaker m = g.Members[0];
                AddSliderRow(card, null, "speaker", m.Ip, g.Coordinator.Ip, m.Volume, m.Muted, ref y, w);
            }

            // "PC audio" switch for each speaker in this card that is paired with the PC over Bluetooth.
            foreach (Speaker m in g.Members)
            {
                PcAudioInfo pa;
                if (st.PcAudio.TryGetValue(m.Uuid, out pa)) AddPcAudioRow(card, m, pa, g.Members.Count > 1, ref y, w);
            }

            card.Height = y + Ui.Px(8);
            return card;
        }

        void AddPcAudioRow(Card card, Speaker m, PcAudioInfo pa, bool named, ref int y, int w)
        {
            Color back = Theme.Card;
            int pad = Ui.Px(14), h = Ui.Px(36);
            card.Controls.Add(new Panel { BackColor = Theme.Dark ? Theme.Bg : Theme.CardBorder, Bounds = new Rectangle(pad, y + Ui.Px(5), w - 2 * pad, 1) });
            y += Ui.Px(8);

            var v = new PcAudioView { EndpointId = pa.EndpointId, SpeakerUuid = m.Uuid, SpeakerName = m.Name, Named = named };
            v.Icon = new GlyphButton { Glyph = Glyphs.Bluetooth, GlyphFont = Theme.FIconSmall, Static = true, BackColor = back, Bounds = new Rectangle(pad - Ui.Px(8), y, Ui.Px(34), h) };
            int tw = Ui.Px(40), th = Ui.Px(20), lx = pad + Ui.Px(30);
            v.Toggle = new ToggleSwitch { BackColor = back, Bounds = new Rectangle(w - pad - tw, y + (h - th) / 2, tw, th) };
            v.Label = MakeLabel("", Theme.FSmall, Theme.Sub, back, new Rectangle(lx, y, w - pad - tw - Ui.Px(8) - lx, h));
            v.Toggle.Click += delegate { TogglePcAudio(v); };
            card.Controls.Add(v.Icon);
            card.Controls.Add(v.Label);
            card.Controls.Add(v.Toggle);
            pcViews.Add(v);
            ShowPcAudio(v, pa.Connected);
            y += h;
        }

        void ShowPcAudio(PcAudioView v, bool connected)
        {
            v.Connected = connected;
            if (v.Busy) return;
            v.Toggle.On = connected;
            string where = v.Named ? " on " + v.SpeakerName : "";
            v.Label.Text = connected ? "PC audio is playing" + where : "Play PC audio" + where;
            v.Label.ForeColor = connected ? Theme.Text : Theme.Sub;
            v.Icon.GlyphColor = connected ? Theme.Accent : Theme.Sub;
            v.Icon.Invalidate();
        }

        void TogglePcAudio(PcAudioView v)
        {
            if (app == null || v.Busy) return;
            bool connect = !v.Connected;
            v.Busy = true;
            v.Toggle.On = connect;
            v.Toggle.Enabled = false;
            v.Label.Text = connect ? "Connecting over Bluetooth…" : "Disconnecting…";
            app.SetPcAudio(v.EndpointId, connect);
        }

        public void PcAudioDone(string endpointId, bool connected)
        {
            foreach (PcAudioView v in pcViews.Where(x => x.EndpointId == endpointId))
            {
                v.Busy = false;
                v.Toggle.Enabled = true;
                ShowPcAudio(v, connected);
            }
        }

        void AddSliderRow(Card card, string label, string kind, string ip, string coordIp, int volume, bool muted, ref int y, int w)
        {
            Color back = Theme.Card;
            int pad = Ui.Px(14), h = Ui.Px(34);
            var row = new SliderRow { Kind = kind, Ip = ip, CoordIp = coordIp, Muted = muted };

            row.MuteButton = new GlyphButton { BackColor = back, Bounds = new Rectangle(pad - Ui.Px(8), y, Ui.Px(34), h) };
            row.MuteButton.Click += delegate { ToggleMute(row); };
            card.Controls.Add(row.MuteButton);

            int sx = pad + Ui.Px(28);
            if (label != null)
            {
                card.Controls.Add(MakeLabel(label, Theme.FSmall, Theme.Sub, back, new Rectangle(sx + Ui.Px(2), y, Ui.Px(76), h)));
                sx += Ui.Px(80);
            }
            int vw = Ui.Px(28);
            row.ValueLabel = MakeLabel("", Theme.FSmall, Theme.Sub, back, new Rectangle(w - pad - vw, y, vw, h));
            row.ValueLabel.TextAlign = ContentAlignment.MiddleRight;
            row.Slider = new VolumeSlider { BackColor = back, Bounds = new Rectangle(sx, y, w - pad - vw - Ui.Px(4) - sx, h) };
            row.Slider.UserChanged += delegate
            {
                if (suppress) return;
                row.LastTouched = DateTime.Now;
                row.ValueLabel.Text = row.Slider.Value.ToString();
                ShowRow(row, row.Slider.Value);
                if (kind == "group") GroupSliderMoved(row);
                else { row.DirectlyMoved = true; pending[row.Key] = row; SpeakerSliderMoved(row); }
            };
            if (kind == "group")
                row.Slider.InteractionStarted += delegate { CaptureBaseline(row); };
            card.Controls.Add(row.Slider);
            card.Controls.Add(row.ValueLabel);

            SetRow(row, volume, muted);
            rows.Add(row);
            y += h;
        }

        // ---- actions

        void Transport(GroupView v, string what)
        {
            if (app == null) return;
            string ip = v.CoordIp;
            if (what == "play")
            {
                v.Playing = !v.Playing;
                v.PlayTouched = DateTime.Now;
                v.Play.SetGlyph(v.Playing ? Glyphs.Pause : Glyphs.Play);
                bool play = v.Playing;
                app.RunUserAction(() => { if (play) Sonos.Play(ip); else Sonos.Pause(ip); }, true);
            }
            else if (what == "next") app.RunUserAction(() => Sonos.Next(ip), true);
            else app.RunUserAction(() => Sonos.Previous(ip), true);
        }

        // Set every speaker in the group to the group's current volume. From then on the group
        // slider moves them together at the same level.
        void MatchVolumes(GroupView v)
        {
            if (app == null) return;
            SliderRow master = rows.FirstOrDefault(r => r.Kind == "group" && r.CoordIp == v.CoordIp);
            List<SliderRow> members = rows.Where(r => r.Kind == "speaker" && r.CoordIp == v.CoordIp).ToList();
            if (master == null || members.Count < 2) return;
            int target = master.Slider.Value;
            foreach (SliderRow r in members)
            {
                r.LastTouched = DateTime.Now;
                SetRow(r, target, r.Muted);
            }
            List<string> ips = members.Select(r => r.Ip).ToList();
            string coord = v.CoordIp;
            app.RunUserAction(() =>
            {
                foreach (string ip in ips) Sonos.SetVolume(ip, target);
                Sonos.SnapshotGroupVolume(coord);
            }, true);
        }

        void UpdateMatchButtons()
        {
            foreach (GroupView v in views)
            {
                if (v.Match == null) continue;
                bool differ = rows.Where(r => r.Kind == "speaker" && r.CoordIp == v.CoordIp)
                                  .Select(r => r.Slider.Value).Distinct().Count() > 1;
                if (v.Match.Visible != differ) v.Match.Visible = differ;
            }
        }

        void ToggleMute(SliderRow row)
        {
            if (app == null) return;
            row.Muted = !row.Muted;
            row.MuteTouched = DateTime.Now;
            ShowRow(row, row.Slider.Value);
            bool group = row.Kind == "group", m = row.Muted;
            string ip = row.Ip;
            app.RunUserAction(() => Sonos.SetMute(group, ip, m), true);
        }

        // ---- updating

        void ShowRow(SliderRow row, int shownValue)
        {
            row.Slider.Muted = row.Muted;
            row.MuteButton.SetGlyph(Glyphs.Volume(row.Muted, shownValue));
            UpdateMatchButtons();
        }

        void SetRow(SliderRow row, int v, bool muted)
        {
            bool old = suppress;
            suppress = true;
            row.Slider.Value = v;
            row.Muted = muted;
            row.ValueLabel.Text = v < 0 ? "\u2013" : v.ToString();
            ShowRow(row, Math.Max(0, v));
            suppress = old;
        }

        bool Busy(SliderRow r)
        {
            return pending.ContainsKey(r.Key) || (DateTime.Now - r.LastTouched).TotalMilliseconds < 1500;
        }

        void ApplyRowValues(Dictionary<string, int> volumes, Dictionary<string, bool> mutes)
        {
            foreach (SliderRow r in rows)
            {
                int v;
                bool m;
                bool hasV = volumes != null && volumes.TryGetValue(r.Key, out v);
                if (!hasV || Busy(r)) v = r.Slider.Value;
                else v = volumes[r.Key];
                bool hasM = mutes != null && mutes.TryGetValue(r.Key, out m);
                m = hasM && (DateTime.Now - r.MuteTouched).TotalMilliseconds > 2500 ? mutes[r.Key] : r.Muted;
                if ((hasV && !Busy(r)) || hasM) SetRow(r, v, m);
            }
        }

        void ApplyNowPlaying(GroupView v, Group g, bool force)
        {
            // While the speaker plays this PC's sound over Bluetooth, say so instead of the last Sonos track.
            string title = g.PcAudio ? "PC audio" : g.Title;
            string sub = g.PcAudio ? "Playing from this PC over Bluetooth" : g.Subtitle;
            if (v.Title.Text != title) v.Title.Text = title;
            if (v.Subtitle.Text != sub) v.Subtitle.Text = sub;
            v.ArtUrl = g.PcAudio ? "" : g.ArtUrl;
            v.Source = g.PcAudio ? "pc" : g.Source;
            v.Art.Set(Art.Get(v.ArtUrl), Glyphs.ForSource(v.Source));
            v.Play.Enabled = !g.PcAudio && g.CanPlayPause;
            v.Prev.Enabled = v.Next.Enabled = !g.PcAudio && g.CanSkip;
            if (force || (DateTime.Now - v.PlayTouched).TotalMilliseconds > 2500)
            {
                v.Playing = g.IsPlaying;
                v.Play.SetGlyph(v.Playing && v.Play.Enabled ? Glyphs.Pause : Glyphs.Play);
            }
        }

        public void RefreshArt()
        {
            foreach (GroupView v in views) v.Art.Set(Art.Get(v.ArtUrl), Glyphs.ForSource(v.Source));
        }

        void UpdateValues(SonosState st)
        {
            subtitle.Text = Subtitle(st);
            foreach (GroupView v in views)
            {
                Group g = st.Groups.FirstOrDefault(x => x.Coordinator.Uuid == v.CoordUuid);
                if (g != null) ApplyNowPlaying(v, g, false);
            }
            foreach (PcAudioView v in pcViews)
            {
                PcAudioInfo pa;
                if (st.PcAudio.TryGetValue(v.SpeakerUuid, out pa)) ShowPcAudio(v, pa.Connected);
            }
            var volumes = new Dictionary<string, int>();
            var mutes = new Dictionary<string, bool>();
            foreach (Group g in st.Groups)
            {
                if (g.Members.Count > 1) { volumes["group|" + g.Coordinator.Ip] = g.GroupVolume; mutes["group|" + g.Coordinator.Ip] = g.GroupMuted; }
                foreach (Speaker m in g.Members) { volumes["speaker|" + m.Ip] = m.Volume; mutes["speaker|" + m.Ip] = m.Muted; }
            }
            ApplyRowValues(volumes, mutes);
        }

        List<SliderRow> MembersOf(string coordIp)
        {
            return rows.Where(r => r.Kind == "speaker" && r.CoordIp == coordIp).ToList();
        }

        void CaptureBaseline(SliderRow group)
        {
            baselines[group.CoordIp] = MembersOf(group.CoordIp).ToDictionary(r => r.Key, r => Math.Max(0, r.Slider.Value));
        }

        // The group volume is the average of its speakers. Moving it scales every speaker proportionally
        // from where they were when the drag started (the same idea Sonos uses). Computing it here lets
        // the speaker sliders follow the mouse instantly; each speaker is then sent its exact volume.
        void GroupSliderMoved(SliderRow group)
        {
            Dictionary<string, int> baseline;
            if (!baselines.TryGetValue(group.CoordIp, out baseline))
            {
                CaptureBaseline(group);
                baseline = baselines[group.CoordIp];
            }
            if (group.Muted && app != null)
            {
                group.Muted = false;
                group.MuteTouched = DateTime.Now;
                ShowRow(group, group.Slider.Value);
                string coord = group.CoordIp;
                app.Post(() => Sonos.SetMute(true, coord, false));
            }
            double avg = baseline.Count == 0 ? 0 : baseline.Values.Average();
            int target = group.Slider.Value;
            foreach (SliderRow m in MembersOf(group.CoordIp))
            {
                int b;
                if (!baseline.TryGetValue(m.Key, out b)) b = m.Slider.Value;
                int v = avg < 0.5 ? target : (int)Math.Round(b * target / avg);
                m.LastTouched = DateTime.Now;
                SetRow(m, Math.Max(0, Math.Min(100, v)), m.Muted);
                pending[m.Key] = m;
            }
        }

        // A single speaker moved: show the new group average right away.
        void SpeakerSliderMoved(SliderRow speaker)
        {
            baselines.Remove(speaker.CoordIp);
            SliderRow group = rows.FirstOrDefault(r => r.Kind == "group" && r.CoordIp == speaker.CoordIp);
            if (group == null) return;
            int avg = (int)Math.Round(MembersOf(speaker.CoordIp).Average(r => (double)Math.Max(0, r.Slider.Value)));
            group.LastTouched = DateTime.Now;
            SetRow(group, avg, group.Muted);
        }

        // Sends the latest speaker volumes. Only one send is in flight at a time; anything that changes
        // meanwhile waits for the next tick, so a fast drag never builds up a queue.
        void FlushPending()
        {
            if (pending.Count == 0 || app == null || sending) return;
            var sends = new List<Tuple<string, int, bool>>();
            foreach (SliderRow r in pending.Values)
            {
                bool unmute = r.Muted && r.DirectlyMoved; // moving a muted slider unmutes it, like Windows does
                if (unmute) { r.Muted = false; r.MuteTouched = DateTime.Now; ShowRow(r, r.Slider.Value); }
                r.DirectlyMoved = false;
                sends.Add(Tuple.Create(r.Ip, r.Slider.Value, unmute));
            }
            pending.Clear();
            sending = true;
            app.Post(() =>
            {
                try
                {
                    foreach (Tuple<string, int, bool> s in sends)
                    {
                        try
                        {
                            if (s.Item3) Sonos.SetMute(false, s.Item1, false);
                            Sonos.SetVolume(s.Item1, s.Item2);
                        }
                        catch { }
                    }
                }
                finally { sending = false; }
            });
        }
    }

    // ================================================================== tray app

    class TrayApp : ApplicationContext
    {
        readonly NotifyIcon notify;
        readonly PopupForm popup;
        readonly Worker worker = new Worker();
        public readonly ContextMenuStrip Menu;
        SonosState state;
        volatile bool refreshQueued;

        public TrayApp()
        {
            popup = new PopupForm(this);
            IntPtr forceHandle = popup.Handle; // needed for BeginInvoke from background threads

            Menu = CreateMenu(this);
            notify = new NotifyIcon { Icon = Icons.Tray(), Text = "Sonos", ContextMenuStrip = Menu, Visible = true };
            notify.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) TogglePopup();
                else if (e.Button == MouseButtons.Middle) TogglePlayback();
            };

            // While the panel is open, keep it in step with changes made elsewhere (phone, Spotify...).
            var poll = new System.Windows.Forms.Timer { Interval = 2000 };
            poll.Tick += delegate { if (popup.Visible && !popup.IsInteracting) RequestRefresh(); };
            poll.Start();

            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            RequestRefresh(); // warm the cache so the first click is instant
        }

        public static ContextMenuStrip CreateMenu(TrayApp app)
        {
            var menu = new ContextMenuStrip
            {
                Renderer = new MenuRenderer(), Font = Theme.FNormal, ShowImageMargin = true,
                Padding = new Padding(0, Ui.Px(4), 0, Ui.Px(4)), DropShadowEnabled = true,
            };
            Func<string, EventHandler, ToolStripMenuItem> item = (text, onClick) =>
                new ToolStripMenuItem(text, null, onClick) { Padding = new Padding(0, Ui.Px(4), Ui.Px(12), Ui.Px(4)) };

            ToolStripMenuItem link = item("Link speakers", delegate { if (app != null) app.RunUserAction(Sonos.JoinAll, true); });
            ToolStripMenuItem unlink = item("Unlink speakers", delegate { if (app != null) app.RunUserAction(Sonos.SplitAll, true); });
            ToolStripMenuItem startup = item("Start with Windows", delegate
            {
                try { Startup.Set(!Startup.Enabled); } catch (Exception ex) { if (app != null) app.ShowError(ex.Message); }
            });
            ToolStripMenuItem find = item("Find speakers again", delegate { if (app != null) app.FindAgain(); });
            ToolStripMenuItem exit = item("Exit", delegate { if (app != null) app.Quit(); });

            menu.Items.AddRange(new ToolStripItem[] { link, unlink, new ToolStripSeparator(), startup, find, new ToolStripSeparator(), exit });
            menu.Opening += delegate
            {
                startup.Checked = Startup.Enabled;
                SonosState st = app == null ? null : app.state;
                link.Enabled = st == null || st.Groups.Count > 1;
                unlink.Enabled = st == null || st.Groups.Any(g => g.Members.Count > 1);
            };
            menu.Opened += delegate { Ui.StyleWindow(menu.Handle, Theme.FlyoutBorder); };
            return menu;
        }

        void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            RunOnUi(() =>
            {
                bool wasDark = Theme.Dark;
                Color oldAccent = Theme.Accent;
                Theme.Load(null);
                notify.Icon = Icons.Tray();
                if (wasDark == Theme.Dark && oldAccent == Theme.Accent) return;
                popup.ResetLayout();
                if (popup.Visible) popup.Render(state);
            });
        }

        protected override void ExitThreadCore()
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            notify.Dispose();
            base.ExitThreadCore();
        }

        public void Quit()
        {
            notify.Visible = false;
            ExitThread();
        }

        public void RunOnUi(Action a)
        {
            if (!popup.IsDisposed) popup.BeginInvoke(a);
        }

        public void Post(Action a) { worker.Post(a); }

        public void RunUserAction(Action a, bool refreshAfter)
        {
            worker.Post(() =>
            {
                try { a(); }
                catch (Exception ex)
                {
                    Log.Write("Speaker action failed: " + ex.GetType().Name + ": " + ex.Message);
                    string msg = Sonos.Friendly(ex);
                    RunOnUi(() => { popup.ResetLayout(); ShowError(msg); });
                }
                if (refreshAfter)
                {
                    Thread.Sleep(350); // give the speakers a moment to settle
                    RequestRefresh();
                }
            });
        }

        // Bluetooth connect/disconnect can take several seconds, so it runs on its own thread
        // rather than holding up speaker commands.
        int pcAudioRequests; // bumped on every toggle, so a stale follow-up check can tell it was overtaken

        public void SetPcAudio(string endpointId, bool connect)
        {
            int request = Interlocked.Increment(ref pcAudioRequests);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                Log.Write("PC audio: " + (connect ? "connect" : "disconnect") + " requested from the panel");
                try
                {
                    if (connect) PcAudio.Connect(endpointId);
                    else PcAudio.Disconnect(endpointId);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Log.Write("PC audio: failed: " + ex.GetType().Name + ": " + ex.Message);
                }
                bool connected = false;
                try { connected = PcAudio.IsConnected(endpointId); } catch { }
                Log.Write("PC audio: done, speaker output is now " + (connected ? "connected" : "disconnected"));
                RunOnUi(() =>
                {
                    popup.PcAudioDone(endpointId, connected);
                    if (error != null) ShowError(error);
                });
                RequestRefresh();

                // Catch the speaker reconnecting by itself shortly after a disconnect.
                if (!connect)
                {
                    Thread.Sleep(4000);
                    if (Volatile.Read(ref pcAudioRequests) != request) return; // toggled again since
                    bool again = false;
                    try { again = PcAudio.IsConnected(endpointId); } catch { }
                    Log.Write("PC audio: 4 s after disconnect the speaker output is " + (again ? "CONNECTED AGAIN" : "still disconnected"));
                    if (again) RequestRefresh();
                }
            });
        }

        public void RequestRefresh()
        {
            if (refreshQueued) return;
            refreshQueued = true;
            worker.Post(() =>
            {
                SonosState s = null;
                try
                {
                    s = Sonos.FetchFull();
                    try { PcAudio.Attach(s); } catch { } // Bluetooth info is a bonus; never block the refresh on it
                }
                finally { refreshQueued = false; }
                RunOnUi(() => Apply(s));
                foreach (Group g in s.Groups)
                    Art.Fetch(g.ArtUrl, global::SonosTray.Ui.Px(48), () => RunOnUi(() => popup.RefreshArt()));
            });
        }

        void Apply(SonosState s)
        {
            state = s;
            Group playing = s.Groups.FirstOrDefault(g => g.IsPlaying && g.Source != "none");
            string tip = playing != null
                ? playing.Title + (playing.Subtitle.Length > 0 ? " \u2013 " + playing.Subtitle : "")
                : "Sonos \u00b7 " + PopupForm.Subtitle(s);
            notify.Text = tip.Length > 63 ? tip.Substring(0, 62) + "\u2026" : tip;
            if (popup.Visible) popup.Render(s);
        }

        void TogglePopup()
        {
            if (popup.Visible) { popup.HidePopup(); return; }
            if ((DateTime.Now - popup.LastHide).TotalMilliseconds < 400) return; // the click that closed it
            popup.Render(state); // instant, from the last known state
            popup.ShowNearTray();
            RequestRefresh();    // then corrected within a moment
        }

        void TogglePlayback()
        {
            if (state == null) return;
            Group g = state.Groups.FirstOrDefault(x => x.IsPlaying && x.CanPlayPause) ?? state.Groups.FirstOrDefault(x => x.CanPlayPause);
            if (g == null) return;
            bool playing = g.IsPlaying;
            string ip = g.Coordinator.Ip;
            RunUserAction(() => { if (playing) Sonos.Pause(ip); else Sonos.Play(ip); }, true);
        }

        public void FindAgain()
        {
            worker.Post(() =>
            {
                Sonos.ForgetKnownIps();
                SonosState s = Sonos.FetchFull();
                RunOnUi(() =>
                {
                    Apply(s);
                    notify.ShowBalloonTip(3000, "Sonos", s.SpeakerCount == 1 ? "Found 1 speaker." : "Found " + s.SpeakerCount + " speakers.", ToolTipIcon.None);
                });
            });
        }

        public void ShowError(string message)
        {
            notify.ShowBalloonTip(4000, "Sonos", message, ToolTipIcon.None);
        }
    }

    // ================================================================== entry point

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;
            ServicePointManager.DefaultConnectionLimit = 8;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; // album art over https
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) Ui.Scale = g.DpiX / 96f;

            if (args.Length >= 1 && args[0] == "--enable-startup") { Startup.Set(true); return; }
            if (args.Length >= 1 && args[0] == "--install") { Install(); return; }
            if (args.Length >= 2 && args[0] == "--audio-info")
            {
                string info;
                try
                {
                    info = PcAudio.Describe() + "\r\nSonos Bluetooth outputs:\r\n" +
                           string.Join("\r\n", PcAudio.FindSonos().Select(p => p.Name + " | connected=" + p.Connected + " | default=" + p.IsDefault));
                }
                catch (Exception ex) { info = ex.ToString(); }
                File.WriteAllText(args[1], info);
                return;
            }
            if (args.Length >= 2 && args[0] == "--render")
            {
                Theme.Load(args.Length >= 3 ? (bool?)(args[2] != "light") : null);
                RenderSnapshot(args[1]);
                return;
            }

            bool createdNew;
            using (new Mutex(true, @"Local\SonosTray", out createdNew))
            {
                if (!createdNew) return; // already running
                Log.Write("Sonos Tray " + Assembly.GetExecutingAssembly().GetName().Version + " started from " + Application.ExecutablePath);
                Theme.Load(null);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.Run(new TrayApp());
            }
        }

        // Copies this build to %LOCALAPPDATA%\SonosTray, registers it to start with Windows, adds a
        // Start menu shortcut and starts it. Run it from the Run box (Win+R) or Explorer.
        static void Install()
        {
            string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SonosTray");
            string from = Path.GetDirectoryName(Application.ExecutablePath);
            string exe = Path.Combine(target, "SonosTray.exe");
            try
            {
                int me = Process.GetCurrentProcess().Id;
                foreach (Process p in Process.GetProcessesByName("SonosTray"))
                {
                    if (p.Id == me) continue;
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
                foreach (Process p in Process.GetProcessesByName("SonosTray.new"))
                {
                    if (p.Id == me) continue;
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }

                Directory.CreateDirectory(Path.Combine(target, "src"));
                if (!string.Equals(Path.GetFullPath(from).TrimEnd('\\'), Path.GetFullPath(target).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(Application.ExecutablePath, exe, true);
                    foreach (string name in new[] { "SonosTray.ico", "speakers.txt", Path.Combine("src", "SonosTray.cs") })
                        if (File.Exists(Path.Combine(from, name))) File.Copy(Path.Combine(from, name), Path.Combine(target, name), true);
                }

                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    k.SetValue("SonosTray", "\"" + exe + "\"");

                string lnkPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Sonos Tray.lnk");
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object lnk = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type lt = lnk.GetType();
                lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { exe });
                lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { target });
                lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { exe + ",0" });
                lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { "Control your Sonos speakers from the tray" });
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);

                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = target, UseShellExecute = true });
                MessageBox.Show("Sonos Tray is installed and running.\n\nIt's in the notification area by the clock, starts with Windows, " +
                                "and is in the Start menu as \"Sonos Tray\".", "Sonos Tray", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Sonos Tray couldn't be installed:\n\n" + ex.Message, "Sonos Tray", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // Diagnostics: show the panel where it normally appears, capture it from the screen (so the
        // compositor's rounded corners and border are included), plus the menu, then exit.
        static void RenderSnapshot(string path)
        {
            var sw = Stopwatch.StartNew();
            SonosState st = Sonos.FetchFull();
            try { PcAudio.Attach(st); } catch { }
            long fetchMs = sw.ElapsedMilliseconds;

            int pendingArt = 0;
            foreach (Group g in st.Groups.Where(x => x.ArtUrl.Length > 0))
            {
                Interlocked.Increment(ref pendingArt);
                Art.Fetch(g.ArtUrl, Ui.Px(48), () => Interlocked.Decrement(ref pendingArt));
            }
            var artWait = Stopwatch.StartNew();
            while (pendingArt > 0 && artWait.ElapsedMilliseconds < 5000) Thread.Sleep(20);
            long artMs = artWait.ElapsedMilliseconds;

            var p = new PopupForm(null);
            p.Render(st);
            // Drawn off-screen, so nothing pops up on the desktop while testing.
            p.Location = new Point(-10000, -10000);
            p.Show();
            Pump(150);
            using (var bmp = new Bitmap(p.Width, p.Height))
            {
                p.DrawToBitmap(bmp, new Rectangle(0, 0, p.Width, p.Height));
                bmp.Save(path);
            }
            p.Close();

            using (Icon ic = Icons.Tray())
            using (Bitmap b = ic.ToBitmap())
            using (var big = new Bitmap(b.Width * 4, b.Height * 4))
            {
                using (Graphics g = Graphics.FromImage(big))
                {
                    g.Clear(Theme.SystemDark ? Color.FromArgb(28, 28, 28) : Color.FromArgb(238, 238, 238));
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImage(b, 0, 0, big.Width, big.Height);
                }
                big.Save(Path.ChangeExtension(path, null) + "-tray.png");
            }
            File.WriteAllText(path + ".txt", "fetch ms: " + fetchMs + "\r\nart ms: " + artMs + "\r\nspeakers: " + st.SpeakerCount + "\r\n" +
                string.Join("\r\n", st.Groups.Select(g => g.Name + " | " + g.TransportState + " | " + g.Source + " | " + g.Title + " | " + g.Subtitle + " | art=" + g.ArtUrl)));
        }

        static void Pump(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(10); }
        }

        static void Capture(Rectangle r, string path)
        {
            using (var bmp = new Bitmap(r.Width, r.Height))
            {
                using (Graphics g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
                bmp.Save(path);
            }
        }
    }
}
