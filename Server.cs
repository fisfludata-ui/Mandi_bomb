// Co-op bomb game server. Compiled by Windows' built-in C# 5 compiler (see start.bat),
// so: no newer C# syntax, and ASCII only (all Mongolian text lives in index.html).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

public class Client
{
    public int Slot;
    Stream net;
    readonly object sendLock = new object();
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    string pending;
    volatile bool closed;

    // Testing only: GAME_LAG=100 makes a local server feel like one ~100 ms away.
    public static readonly int Lag = ReadLag();
    static int ReadLag() { int v; return int.TryParse(Environment.GetEnvironmentVariable("GAME_LAG"), out v) ? v : 0; }

    public Client(Stream s)
    {
        net = s;
        Thread t = new Thread(WriteLoop);
        t.IsBackground = true;
        t.Start();
    }

    // Only the newest state matters: a slow phone skips frames instead of lagging behind.
    public void Post(string s) { Interlocked.Exchange(ref pending, s); wake.Set(); }

    public void Close() { closed = true; wake.Set(); try { net.Close(); } catch { } }

    void WriteLoop()
    {
        try
        {
            while (!closed)
            {
                wake.WaitOne();
                string s = Interlocked.Exchange(ref pending, null);
                if (s != null && Lag > 0) Thread.Sleep(Lag / 2);
                if (s != null) Frame(1, Encoding.UTF8.GetBytes(s));
            }
        }
        catch { Close(); }
    }

    public void Frame(int op, byte[] d)
    {
        int h = d.Length < 126 ? 2 : 4; // states are always far below 64 KB
        byte[] f = new byte[h + d.Length];
        f[0] = (byte)(0x80 | op);
        if (h == 2) f[1] = (byte)d.Length;
        else { f[1] = 126; f[2] = (byte)(d.Length >> 8); f[3] = (byte)d.Length; }
        Buffer.BlockCopy(d, 0, f, h, d.Length);
        lock (sendLock) net.Write(f, 0, f.Length);
    }
}

public static class GameServer
{
    static string root;
    static int port;
    static bool local, online;
    static Game home; // the single game on a home network
    // Online, every group of players gets its own game under a 4-digit room code.
    static readonly Dictionary<string, Game> rooms = new Dictionary<string, Game>();
    static readonly Random codes = new Random();
    const int MAXROOMS = 100;

    // Home network: start.bat
    public static void Run(string rootDir, int portNo, bool localOnly) { Start(rootDir, portNo, localOnly, false); }

    // Free online host: Main.cs
    public static void RunOnline(string rootDir, int portNo) { Start(rootDir, portNo, false, true); }

    static void Begin(Game g)
    {
        Thread t = new Thread(g.Loop);
        t.IsBackground = true;
        t.Start();
    }

    static void Start(string rootDir, int portNo, bool localOnly, bool isOnline)
    {
        root = rootDir; port = portNo; local = localOnly; online = isOnline;
        TcpListener l = new TcpListener(localOnly ? IPAddress.Loopback : IPAddress.Any, port);
        l.Start();
        if (online)
        {
            Console.WriteLine("Online server on port " + port);
            Thread j = new Thread(Janitor);
            j.IsBackground = true;
            j.Start();
        }
        else
        {
            home = new Game(localOnly);
            Begin(home);
            Console.WriteLine("Server: http://localhost:" + port + "/host");
            foreach (string u in Urls()) Console.WriteLine("Phones: " + u);
            if (!localOnly)
            {
                try { Process.Start("http://localhost:" + port + "/host"); } catch { }
            }
        }
        while (true)
        {
            TcpClient c = l.AcceptTcpClient();
            Thread h = new Thread(delegate() { Handle(c); });
            h.IsBackground = true;
            h.Start();
        }
    }

    // Closes rooms nobody has been in for 10 minutes.
    static void Janitor()
    {
        while (true)
        {
            Thread.Sleep(30000);
            lock (rooms)
                foreach (string code in new List<string>(rooms.Keys))
                {
                    Game g = rooms[code];
                    if (g.Count() == 0 && (DateTime.UtcNow - g.Seen).TotalMinutes > 10) { g.Dead = true; rooms.Remove(code); }
                }
        }
    }

    static string NewRoom()
    {
        lock (rooms)
        {
            if (rooms.Count >= MAXROOMS) return null;
            string code;
            do code = codes.Next(1000, 10000).ToString(); while (rooms.ContainsKey(code));
            Game g = new Game(false);
            rooms[code] = g;
            Begin(g);
            return code;
        }
    }

    static Game Room(string code)
    {
        if (!online) return home;
        Game g;
        lock (rooms) rooms.TryGetValue(code ?? "", out g);
        return g;
    }

    static string Param(string query, string name)
    {
        foreach (string part in query.TrimStart('?').Split('&'))
            if (part.StartsWith(name + "=")) return Uri.UnescapeDataString(part.Substring(name.Length + 1));
        return "";
    }

    static List<string> Urls()
    {
        if (online) return new List<string>();
        List<string> r = new List<string>();
        foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up) continue;
            IPInterfaceProperties p = n.GetIPProperties();
            bool gateway = false;
            foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) gateway = true;
            if (!gateway) continue;
            foreach (UnicastIPAddressInformation a in p.UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork) r.Add("http://" + a.Address + ":" + port);
        }
        return r;
    }

    static void Handle(TcpClient tcp)
    {
        try
        {
            tcp.NoDelay = true;
            tcp.ReceiveTimeout = 8000; // phones send a heartbeat every second
            tcp.SendTimeout = 4000;
            NetworkStream net = tcp.GetStream();
            BufferedStream rd = new BufferedStream(net, 4096);
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                int b = rd.ReadByte();
                if (b < 0 || sb.Length > 8192) return;
                sb.Append((char)b);
                if (b == '\n' && sb.ToString().EndsWith("\r\n\r\n")) break;
            }
            string[] lines = sb.ToString().Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string[] req = lines[0].Split(' ');
            if (req.Length < 2) return;
            Dictionary<string, string> hd = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int k = lines[i].IndexOf(':');
                if (k > 0) hd[lines[i].Substring(0, k).Trim()] = lines[i].Substring(k + 1).Trim();
            }
            string path = req[1].Split('?')[0], key = req[1].Substring(path.Length);
            if (path == "/ws" && hd.ContainsKey("Sec-WebSocket-Key"))
            {
                string origin, host;
                hd.TryGetValue("Origin", out origin); hd.TryGetValue("Host", out host);
                if (origin != "http://" + host && origin != "https://" + host) { Http(net, "403 Forbidden", "text/plain", "no"); return; }
                string acc;
                using (SHA1 sha = SHA1.Create())
                    acc = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(hd["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                byte[] r = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + acc + "\r\n\r\n");
                net.Write(r, 0, r.Length);
                Socket(net, rd, key);
            }
            else if (path == "/" || path == "/host")
                Http(net, "200 OK", "text/html; charset=utf-8", File.ReadAllText(Path.Combine(root, "index.html"), Encoding.UTF8)
                    .Replace("__URLS__", string.Join(" ", Urls().ToArray())).Replace("__MODE__", online ? "online" : "lan"));
            else if (path == "/status" && !online)
                Http(net, "200 OK", "application/json", "{\"n\":" + home.Count() + "}");
            else if (path == "/new" && online)
            {
                string code = NewRoom();
                Http(net, "200 OK", "application/json", code == null ? "{\"busy\":1}" : "{\"room\":\"" + code + "\"}");
            }
            else if (path == "/health") Http(net, "200 OK", "text/plain", "ok");
            else Http(net, "404 Not Found", "text/plain", "not found");
        }
        catch { }
        finally { try { tcp.Close(); } catch { } }
    }

    static void Http(Stream s, string status, string type, string body)
    {
        byte[] b = Encoding.UTF8.GetBytes(body);
        byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + b.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        s.Write(h, 0, h.Length);
        s.Write(b, 0, b.Length);
        s.Flush();
    }

    static byte[] Need(Stream s, int n)
    {
        byte[] b = new byte[n];
        int o = 0;
        while (o < n)
        {
            int k = s.Read(b, o, n - o);
            if (k <= 0) throw new IOException("closed");
            o += k;
        }
        return b;
    }

    static void Socket(Stream net, Stream rd, string key)
    {
        Client c = new Client(net);
        Game game = Room(Param(key, "r"));
        if (game == null)
        {
            c.Frame(1, Encoding.UTF8.GetBytes("{\"noroom\":1}"));
            Thread.Sleep(300);
            c.Close();
            return;
        }
        if (key.Contains("k=")) key = Param(key, "k");
        if (!game.Join(c, key))
        {
            c.Frame(1, Encoding.UTF8.GetBytes("{\"full\":1}"));
            Thread.Sleep(300);
            c.Close();
            return;
        }
        try
        {
            while (true)
            {
                byte[] h = Need(rd, 2);
                int op = h[0] & 15, len = h[1] & 127;
                if ((h[1] & 128) == 0 || len == 127) break;
                if (len == 126) { byte[] e = Need(rd, 2); len = e[0] * 256 + e[1]; }
                if (len > 1024) break;
                byte[] m = Need(rd, 4);
                byte[] d = Need(rd, len);
                for (int i = 0; i < len; i++) d[i] ^= m[i & 3];
                if (op == 8) break;
                if (op == 9) c.Frame(10, d);
                if (op == 1 && Client.Lag > 0) Thread.Sleep(Client.Lag / 2);
                if (op == 1) game.Message(c, Encoding.UTF8.GetString(d));
            }
        }
        catch { }
        finally { game.Leave(c); c.Close(); }
    }
}

public class Player
{
    public Client C;
    public string Key = ""; // which phone this is, so it gets its own hero back after a dropout
    public int Ch, Dir = 2, Input, MaxHp, Hp, Bombs, Range, Kills;
    public int Wins; // rounds won in the versus mode
    public int Team, Alt, Ping;
    public double Seen; // when the phone last sent where its hero is (online play)
    public bool PhoneMoving; // Alt: second direction, used while the main one is blocked
    public bool In, Kid, Ready, Shield, Down, Want, Moving;
    public double X, Y, Inv, Revive, Away;
    public int SBombs, SRange, SKills; // stats at level start, restored on retry
    public bool SShield;
    public bool On { get { return C != null; } }
    public bool Alive { get { return C != null && !Down; } }
    // A phone that just dropped out gets time to reconnect before the level counts as lost.
    public bool Back { get { return C == null && !Down && Away < 15; } }
}

public class Bomb { public int X, Y, Owner, Range; public double Fuse; }
public class Item { public int X, Y, Kind; }
public class Danger { public int X, Y; public double T; }
public class Ev { public int Id; public string Name; public int X, Y; public double T; }

public class Monster
{
    public int Id, Kind, Tx, Ty, Dir, Hp, MaxHp;
    public double X, Y, Speed, Inv, Next;
    public bool Rush;
}

public class Game
{
    const int STAGES = 6, LEVELS = 24, N = 4, BOSSFIRE = 1 << N; // four chapters of six levels, each ending with a boss
    static int W = 13, H = 11; // set per level from the number of players; always odd
    // TANK takes two hits, RUNNER charges at heroes it sees, BOMBER sets the ground around it on fire
    const int SLIME = 0, GHOST = 1, CHASER = 2, BOSS = 3, TANK = 4, RUNNER = 5, BOMBER = 6;
    static readonly int[] KINDS = { SLIME, GHOST, CHASER, TANK, RUNNER, BOMBER }; // columns of WAVES
    static readonly int[] GROWW = { 0, 2, 2, 4 }, GROWH = { 0, 0, 2, 2 }; // bigger boards in later chapters
    static readonly int[] DX = { 0, 0, 1, 0, -1 }; // 1 up, 2 right, 3 down, 4 left
    static readonly int[] DY = { 0, -1, 0, 1, 0 };
    static readonly int[,] WAVES = {
        { 3, 0, 0, 0, 0, 0 }, { 4, 1, 0, 0, 0, 0 }, { 3, 0, 2, 0, 0, 0 }, { 1, 2, 3, 0, 0, 0 }, { 0, 3, 4, 0, 0, 0 }, { 2, 0, 0, 0, 0, 0 },
        { 3, 1, 1, 1, 0, 0 }, { 2, 2, 2, 1, 0, 0 }, { 1, 2, 3, 2, 0, 0 }, { 0, 3, 3, 2, 0, 0 }, { 0, 2, 4, 3, 0, 0 }, { 0, 2, 0, 0, 0, 0 },
        { 2, 1, 1, 1, 2, 0 }, { 1, 2, 1, 2, 2, 0 }, { 0, 2, 2, 2, 3, 0 }, { 0, 3, 2, 2, 2, 0 }, { 0, 2, 3, 2, 3, 0 }, { 0, 0, 1, 0, 1, 0 },
        { 2, 1, 1, 1, 1, 2 }, { 1, 2, 1, 1, 2, 2 }, { 0, 2, 2, 2, 2, 2 }, { 0, 3, 2, 2, 2, 2 }, { 0, 2, 3, 2, 2, 3 }, { 0, 0, 1, 1, 1, 0 } };

    readonly object gate = new object();
    readonly Random rnd = new Random();
    readonly bool debug;
    public volatile bool Dead;
    public DateTime Seen = DateTime.UtcNow;
    double clock; // game time in seconds
    Player[] P = new Player[N];
    int[,] grid = new int[W, H]; // 0 floor, 1 wall, 2 crate
    double[,] fire = new double[W, H];
    int[,] fireBy = new int[W, H]; // bit i: player i's bomb; BOSSFIRE: boss
    int[,] hidden = new int[W, H]; // item kind + 1 under a crate
    List<Bomb> bombs = new List<Bomb>();
    List<Item> items = new List<Item>();
    List<Monster> mons = new List<Monster>();
    List<Danger> dangers = new List<Danger>();
    List<Ev> evs = new List<Ev>();
    string phase = "lobby";
    int level = 1, ids = 1, evId = 1;
    double timer, empty, bossFire, bossCall;
    bool paused;
    // Versus mode: everyone for themselves, last one standing takes the round.
    const int GOAL = 3;
    const double ROUND = 90, FALL = 0.35; // seconds until walls start falling, and between two of them
    bool versus, teams; // teams: two sides, whose members cannot hurt each other and can revive each other
    int[] teamWins = new int[2];
    int chapter; // where a new co-op game starts
    int winner = -1; // hero, or side when playing in teams
    double left, fall;
    List<int> closing = new List<int>(); // floor tiles in the order they get walled up

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

    int Chap { get { return versus ? 0 : (level - 1) / STAGES; } }

    int OnTeam(int t, Player me) { int n = 0; foreach (Player p in P) if (p != me && p.On && p.Team == t) n++; return n; }

    bool CanStart() { return Online() > 1 && (!teams || (OnTeam(0, null) > 0 && OnTeam(1, null) > 0)); }

    bool Friends(Player a, Player b) { return !versus || (teams && a.Team == b.Team); }

    public Game(bool dbg) { debug = dbg; for (int i = 0; i < N; i++) { P[i] = new Player(); P[i].Ch = i; } }

    public int Count() { lock (gate) return Online(); }

    int Online() { int n = 0; foreach (Player p in P) if (p.On) n++; return n; }

    bool Taken(int ch, Player me) { foreach (Player p in P) if (p != me && p.On && p.Ch == ch) return true; return false; }

    public bool Join(Client c, string key)
    {
        lock (gate)
        {
            int slot = -1;
            // The same phone first, then an unused hero, then one whose player has gone.
            for (int i = N - 1; i >= 0; i--) if (!P[i].On) slot = i;
            for (int i = N - 1; i >= 0; i--) if (!P[i].On && !P[i].In) slot = i;
            for (int i = 0; i < N; i++) if (key != "" && P[i].Key == key && (P[i].On || P[i].In)) slot = i;
            if (slot < 0) return false;
            Player p = P[slot];
            if (p.On) p.C.Close();
            c.Slot = slot;
            if (!p.In) p.Team = OnTeam(0, p) > OnTeam(1, p) ? 1 : 0;
            if (versus && phase != "lobby" && !p.In) { p.Down = true; p.Hp = 0; } // sits out until the next round
            p.C = c; p.Key = key; p.In = true; p.Ready = false; p.Input = 0; p.Want = false; p.Inv = 3;
            if (phase == "lobby") for (int ch = 0; ch < 8 && Taken(p.Ch, p); ch++) p.Ch = ch;
            return true;
        }
    }

    public void Leave(Client c)
    {
        lock (gate)
        {
            Player p = P[c.Slot];
            if (p.C == c) { p.C = null; p.Ready = false; p.Input = 0; if (phase == "lobby") p.In = false; }
        }
    }

    public void Message(Client c, string m)
    {
        if (m.Length == 0) return;
        lock (gate)
        {
            Player p = P[c.Slot];
            if (p.C != c) return;
            int v = 0;
            if (m.Length > 1) int.TryParse(m.Substring(1), out v);
            switch (m[0])
            {
                case 'd': // "d1", or "d12": up, and right while up is blocked
                    int main = v > 9 ? v / 10 : v, alt = v > 9 ? v % 10 : 0;
                    if (main >= 0 && main <= 4 && alt <= 4) { p.Input = main; p.Alt = alt; }
                    break;
                case 'b': p.Want = true; break;
                case 'i': p.Ping = v; break; // echoed back so the phone can measure the delay
                case 'v': Moved(p, m); break;
                case 'c': if (phase == "lobby" && v >= 0 && v < 8 && !Taken(v, p)) p.Ch = v; break;
                case 'h': if (phase == "lobby") p.Kid = v == 1; break;
                case 'r': if (phase == "lobby") p.Ready = v == 1; break;
                case 'm':
                    if (phase != "lobby" || v < 0 || v > 2 || (versus == (v > 0) && teams == (v == 2))) break;
                    versus = v > 0; teams = v == 2;
                    foreach (Player o in P) o.Ready = false; // everybody agrees to the new mode again
                    break;
                case 't': if (phase == "lobby" && (v == 0 || v == 1) && p.Team != v) { p.Team = v; p.Ready = false; } break;
                case 'g': if (phase == "lobby" && v >= 0 && v < LEVELS / STAGES) chapter = v; break;
                case 's': if (phase == "lobby" && !versus && Online() == 1) NewGame(); break;
                case 'p': if (phase == "play") paused = v == 1; break;
                case 'q': if (paused || phase == "win") Lobby(); break;
                case 'x': if (debug && v >= 1 && v <= LEVELS) { NewGame(); level = v; StartLevel(); } break;
                case 'k': if (debug && v == 9) mons.Clear(); if (debug && v == 8) left = 2; break;
            }
        }
    }

    // Online the phone moves its own hero at once and reports where it went; the server only
    // checks that the step is possible, so the hero does not lag behind the thumb.
    void Moved(Player p, string m)
    {
        string[] a = m.Substring(1).Split(',');
        int nx, ny, d, mv;
        if (a.Length != 4 || !int.TryParse(a[0], out nx) || !int.TryParse(a[1], out ny) || !int.TryParse(a[2], out d) || !int.TryParse(a[3], out mv)) return;
        if (phase != "play" || paused || p.Down || d < 1 || d > 4) return;
        double x = nx / 100.0, y = ny / 100.0, since = Math.Min(0.6, clock - p.Seen);
        if (x < 1 || y < 1 || x > W - 2 || y > H - 2) return;
        if (Math.Abs(x - p.X) + Math.Abs(y - p.Y) > 3.2 * since * 1.5 + 0.35) return;
        int tx = R(x), ty = R(y);
        if (grid[tx, ty] != 0 || (BombAt(tx, ty) != null && (tx != R(p.X) || ty != R(p.Y)))) return;
        p.X = x; p.Y = y; p.Dir = d; p.PhoneMoving = mv == 1; p.Seen = clock;
    }

    void Lobby() { phase = "lobby"; paused = false; foreach (Player p in P) { p.Ready = false; p.In = p.On; } }

    void NewGame()
    {
        int boost = versus ? 0 : chapter; // starting late comes with some of the power missed
        teamWins[0] = teamWins[1] = 0;
        foreach (Player p in P)
        {
            p.MaxHp = p.Kid ? 5 : 3; p.Hp = p.MaxHp;
            p.SBombs = (p.Kid ? 2 : 1) + boost; p.SRange = 2 + boost; p.SKills = 0; p.SShield = false; p.Away = p.On ? 0 : 99; p.Wins = 0;
        }
        level = boost * STAGES + 1;
        StartLevel();
    }

    void StartLevel()
    {
        phase = "play"; paused = false; timer = 0; bossFire = 5; bossCall = 9;
        bombs.Clear(); items.Clear(); mons.Clear(); dangers.Clear();
        int online = Online();
        W = online > 3 ? 17 : online > 2 ? 15 : 13;
        H = online > 3 ? 13 : 11;
        int chap = Chap;
        W += GROWW[chap]; H += GROWH[chap];
        grid = new int[W, H]; fire = new double[W, H]; fireBy = new int[W, H]; hidden = new int[W, H];
        for (int i = 0; i < N; i++) // one corner each
        {
            Player p = P[i];
            p.X = i < 2 ? 1 : W - 2; p.Y = i % 2 == 0 ? 1 : H - 2;
            p.Dir = i < 2 ? 2 : 4; p.Down = false; p.Inv = 3; p.Revive = 0; p.Want = false;
            p.Bombs = p.SBombs; p.Range = p.SRange; p.Shield = p.SShield; p.Kills = p.SKills;
        }
        if (versus)
        {
            // Corners 0 and 1 are opposite each other; sides fill up from their own end of the board.
            int[][] order = { new int[] { 0, 3, 2, 1 }, new int[] { 1, 2, 3, 0 } };
            bool[] used = new bool[4];
            int next = 0;
            foreach (Player p in P)
            {
                p.Hp = p.MaxHp;
                if (!p.In) continue;
                int seat = next++;
                if (teams) foreach (int o in order[p.Team]) if (!used[o]) { seat = o; break; }
                used[seat] = true;
                p.X = seat == 0 || seat == 3 ? 1 : W - 2; p.Y = seat == 0 || seat == 2 ? 1 : H - 2;
                p.Dir = p.X == 1 ? 2 : 4;
            }
        }
        winner = -1; left = ROUND; fall = 0;
        closing.Clear();
        for (int r = 1; r <= H / 2; r++) // rings from the outside in, clockwise
        {
            int x1 = W - 1 - r, y1 = H - 1 - r;
            for (int x = r; x <= x1; x++) closing.Add(x * 100 + r);
            for (int y = r + 1; y <= y1; y++) closing.Add(x1 * 100 + y);
            if (y1 > r) for (int x = x1 - 1; x >= r; x--) closing.Add(x * 100 + y1);
            if (x1 > r) for (int y = y1 - 1; y > r; y--) closing.Add(r * 100 + y);
        }
        closing.RemoveAll(delegate(int c) { return c / 100 % 2 == 0 && c % 100 % 2 == 0; });
        bool boss = !versus && level % STAGES == 0;
        for (int x = 0; x < W; x++)
            for (int y = 0; y < H; y++)
            {
                bool wall = x == 0 || y == 0 || x == W - 1 || y == H - 1 || (x % 2 == 0 && y % 2 == 0);
                int ex = Math.Min(x, W - 1 - x), cy = Math.Min(y, H - 1 - y);
                bool spawn = (ex <= 3 && cy == 1) || (ex == 1 && cy <= 3);
                grid[x, y] = wall ? 1 : (!spawn && rnd.NextDouble() < (boss ? 0.3 : versus ? 0.65 : 0.5) ? 2 : 0);
            }
        List<int> wave = new List<int>();
        if (!versus) for (int k = 0; k < KINDS.Length; k++) for (int n = 0; n < WAVES[level - 1, k]; n++) wave.Add(KINDS[k]);
        foreach (int kind in wave) Spawn(kind);
        // More heroes, more monsters, and more to find.
        int more = Math.Max(0, Online() - 2);
        for (int n = 0; !versus && n < more * (level < 3 ? 1 : 2); n++) Spawn(wave[rnd.Next(wave.Count)]);
        if (boss)
        {
            Spawn(BOSS);
            Monster king = mons[mons.Count - 1];
            king.Hp = king.MaxHp = 8 + 4 * more + 4 * chap;
        }

        List<int> crates = new List<int>();
        for (int x = 0; x < W; x++) for (int y = 0; y < H; y++) if (grid[x, y] == 2) crates.Add(x * 100 + y);
        // 0 fire, 1 bomb, 2 shield, 3 heart
        List<int> loot = new List<int>(new int[] { 0, 1, 0, 1, 3, 2, rnd.Next(4), rnd.Next(4) });
        for (int n = 0; n < more; n++) loot.AddRange(new int[] { 0, 1, rnd.Next(4) });
        for (int n = 0; n < chap; n++) loot.AddRange(new int[] { 3, rnd.Next(4) });
        if (versus) loot.AddRange(new int[] { 0, 1, 0, 1, 2 });
        foreach (int kind in loot)
        {
            if (crates.Count == 0) break;
            int j = rnd.Next(crates.Count);
            hidden[crates[j] / 100, crates[j] % 100] = kind + 1;
            crates.RemoveAt(j);
        }
        Emit("start", 0, 0);
    }

    void Spawn(int kind)
    {
        for (int tries = 0; tries < 200; tries++)
        {
            int x = kind == BOSS ? W / 2 | 1 : 1 + 2 * rnd.Next(W / 2), y = kind == BOSS ? H / 2 | 1 : 1 + 2 * rnd.Next(H / 2);
            bool used = Math.Min(x, W - 1 - x) + Math.Min(y, H - 1 - y) < 6; // too close to a corner
            if (kind == BOSS) mons.RemoveAll(delegate(Monster o) { return o.Tx == x && o.Ty == y; });
            foreach (Monster o in mons) if (o.Tx == x && o.Ty == y) used = true;
            if (used) continue;
            Add(kind, x, y);
            return;
        }
    }

    void Add(int kind, int x, int y)
    {
        grid[x, y] = 0;
        Monster m = new Monster();
        m.Id = ids++; m.Kind = kind; m.X = m.Tx = x; m.Y = m.Ty = y;
        m.Speed = (kind == SLIME ? 1.2 : kind == GHOST ? 1.4 : kind == CHASER ? 1.9 : kind == TANK ? 1.0 : 1.3) * (1 + 0.05 * Chap);
        m.Hp = m.MaxHp = kind == BOSS ? 8 : kind == TANK ? 2 : 1;
        m.Next = 3 + rnd.NextDouble() * 3;
        mons.Add(m);
    }

    void Emit(string n, double x, double y)
    {
        Ev e = new Ev();
        e.Id = evId++; e.Name = n; e.X = (int)(x * 100); e.Y = (int)(y * 100); e.T = 1;
        evs.Add(e);
    }

    public void Loop()
    {
        try { timeBeginPeriod(1); } catch { } // otherwise Windows rounds short sleeps up to 16 ms steps; not there on Linux
        Stopwatch sw = Stopwatch.StartNew();
        double last = 0;
        while (!Dead)
        {
            double now = sw.Elapsed.TotalSeconds, dt = Math.Min(0.1, now - last);
            last = now;
            try
            {
                lock (gate)
                {
                    clock += dt;
                    Tick(dt);
                    if (Online() > 0)
                    {
                        Seen = DateTime.UtcNow;
                        string s = State();
                        for (int i = 0; i < N; i++) if (P[i].On) P[i].C.Post("{\"you\":" + i + ",\"pg\":" + P[i].Ping + "," + s);
                    }
                }
            }
            catch (Exception e) { Console.WriteLine(e); }
            Thread.Sleep(Math.Max(1, 20 - (int)((sw.Elapsed.TotalSeconds - now) * 1000)));
        }
    }

    static int R(double v) { return (int)Math.Floor(v + 0.5); }

    Bomb BombAt(int x, int y)
    {
        foreach (Bomb b in bombs) if (b.X == x && b.Y == y) return b;
        return null;
    }

    bool Free(int x, int y) { return grid[x, y] == 0 && BombAt(x, y) == null; }

    void Tick(double dt)
    {
        for (int i = evs.Count - 1; i >= 0; i--) { evs[i].T -= dt; if (evs[i].T <= 0) evs.RemoveAt(i); }
        if (phase == "lobby")
        {
            bool all = CanStart();
            foreach (Player p in P) if (p.On && !p.Ready) all = false;
            if (all) NewGame();
            return;
        }
        if (Online() == 0)
        {
            empty += dt;
            if (empty > 120) Lobby();
            return; // frozen until somebody comes back
        }
        empty = 0;
        if (paused) return;
        if (phase == "clear" || phase == "fail")
        {
            timer -= dt;
            if (timer > 0) return;
            if (versus && !CanStart()) { Lobby(); return; }
            if (phase == "clear") level++;
            else foreach (Player p in P) p.Hp = p.MaxHp;
            StartLevel();
            return;
        }
        if (phase != "play") return;

        for (int x = 0; x < W; x++) for (int y = 0; y < H; y++)
            if (fire[x, y] > 0) { fire[x, y] -= dt; if (fire[x, y] <= 0) fireBy[x, y] = 0; }

        for (int i = 0; i < N; i++) if (P[i].On) { P[i].Away = 0; TickPlayer(P[i], i, dt); } else P[i].Away += dt;

        foreach (Bomb b in bombs) b.Fuse -= dt;
        while (true)
        {
            Bomb due = null;
            foreach (Bomb b in bombs) if (b.Fuse <= 0) { due = b; break; }
            if (due == null) break;
            Explode(due);
        }

        foreach (Monster m in mons.ToArray()) TickMonster(m, dt);
        for (int i = dangers.Count - 1; i >= 0; i--)
        {
            Danger d = dangers[i];
            d.T -= dt;
            if (d.T > 0) continue;
            dangers.RemoveAt(i);
            fire[d.X, d.Y] = 0.6; fireBy[d.X, d.Y] |= BOSSFIRE;
            Emit("zap", d.X, d.Y);
        }
        bool hope = false;
        foreach (Player p in P) if (p.Back) hope = true;
        for (int i = 0; i < N; i++) if (P[i].Alive) CheckHurt(P[i], i);
        foreach (Player p in P) if (p.Alive) hope = true;

        if (versus)
        {
            left -= dt;
            if (left <= 0) CloseIn(dt);
            int standing = 0, last = -1;
            for (int i = 0; i < N; i++)
            {
                if (!P[i].In || !(P[i].Alive || P[i].Back)) continue;
                int side = teams ? P[i].Team : i;
                if (side != last) standing++;
                last = side;
            }
            if (standing > 1) return;
            winner = last;
            int wins = winner < 0 ? 0 : teams ? ++teamWins[winner] : ++P[winner].Wins;
            phase = wins >= GOAL ? "win" : "clear";
            timer = 4;
            Emit(phase == "win" ? "win" : winner >= 0 ? "clear" : "fail", 6, 5);
        }
        else if (mons.Count == 0)
        {
            foreach (Player p in P)
            {
                p.Hp = Math.Min(p.MaxHp, (p.Down ? 0 : p.Hp) + 1); p.Down = false;
                p.SBombs = p.Bombs; p.SRange = p.Range; p.SShield = p.Shield; p.SKills = p.Kills;
            }
            dangers.Clear();
            if (level == LEVELS) { phase = "win"; Emit("win", 6, 5); }
            else
            {
                if (level % STAGES == 0) foreach (Player p in P) p.Hp = p.MaxHp;
                phase = "clear"; timer = level % STAGES == 0 ? 5 : 3.5; Emit("clear", 6, 5);
            }
        }
        else if (!hope) { phase = "fail"; timer = 4; Emit("fail", 6, 5); }
    }

    void CloseIn(double dt)
    {
        fall -= dt;
        if (fall > 0 || closing.Count == 0) return;
        fall = FALL;
        int x = closing[0] / 100, y = closing[0] % 100;
        closing.RemoveAt(0);
        grid[x, y] = 1; fire[x, y] = 0; hidden[x, y] = 0;
        bombs.RemoveAll(delegate(Bomb b) { return b.X == x && b.Y == y; });
        items.RemoveAll(delegate(Item t) { return t.X == x && t.Y == y; });
        Emit("wall", x, y);
        foreach (Player p in P)
            if (p.In && !p.Down && R(p.X) == x && R(p.Y) == y) { p.Hp = 0; p.Down = true; Emit("down", p.X, p.Y); }
    }

    void TickPlayer(Player p, int idx, double dt)
    {
        p.Inv = Math.Max(0, p.Inv - dt);
        bool want = p.Want;
        p.Want = false;
        p.Moving = false;
        if (p.Down)
        {
            if ((versus && !teams) || grid[R(p.X), R(p.Y)] == 1) return; // out for this round
            bool helper = false;
            foreach (Player o in P) if (o.Alive && Friends(o, p) && Math.Abs(o.X - p.X) + Math.Abs(o.Y - p.Y) < 1.25) helper = true;
            if (helper) p.Revive += dt / 1.5;
            else p.Revive = Math.Max(0, p.Revive - dt);
            if (p.Revive >= 1) { p.Down = false; p.Hp = p.Kid ? 2 : 1; p.Inv = 3; p.Revive = 0; Emit("revive", p.X, p.Y); }
            return;
        }
        if (clock - p.Seen < 0.3) p.Moving = p.PhoneMoving;
        else if (p.Input > 0)
        {
            p.Dir = p.Input;
            p.Moving = Walk(p, p.Input, dt);
            if (!p.Moving && p.Alt > 0 && Walk(p, p.Alt, dt)) { p.Moving = true; p.Dir = p.Alt; }
        }
        int x = R(p.X), y = R(p.Y);
        if (want && BombAt(x, y) == null)
        {
            int n = 0;
            foreach (Bomb b in bombs) if (b.Owner == idx) n++;
            if (n < p.Bombs)
            {
                Bomb b = new Bomb();
                b.X = x; b.Y = y; b.Owner = idx; b.Range = p.Range; b.Fuse = 2.2;
                bombs.Add(b);
                Emit("put", x, y);
            }
        }
        for (int i = items.Count - 1; i >= 0; i--)
        {
            Item t = items[i];
            if (t.X != x || t.Y != y) continue;
            items.RemoveAt(i);
            if (t.Kind == 0) p.Range = Math.Min(7, p.Range + 1);
            if (t.Kind == 1) p.Bombs = Math.Min(6, p.Bombs + 1);
            if (t.Kind == 2) p.Shield = true;
            if (t.Kind == 3) p.Hp = Math.Min(p.MaxHp, p.Hp + 1);
            Emit("item" + t.Kind, x, y);
        }
    }

    bool Walk(Player p, int dir, double dt)
    {
        double ox = p.X, oy = p.Y, step = 3.2 * dt;
        if (DX[dir] != 0) Move(ref p.X, ref p.Y, DX[dir], step, false);
        else Move(ref p.Y, ref p.X, DY[dir], step, true);
        return Math.Abs(ox - p.X) + Math.Abs(oy - p.Y) > 0.0001;
    }

    // Moves along axis a, sliding along b to line up with the corridor and round corners.
    void Move(ref double a, ref double b, int s, double step, bool swap)
    {
        int ca = R(a), cb = R(b);
        double off = b - cb;
        bool ahead = swap ? Free(cb, ca + s) : Free(ca + s, cb);
        if (ahead || (a - ca) * s < -0.0001)
        {
            double fix = Math.Min(Math.Abs(off), step);
            b -= Math.Sign(off) * fix;
            step -= fix;
            a += s * step;
            if (!ahead && (a - ca) * s > 0) a = ca;
        }
        else if (Math.Abs(off) > 0.1)
        {
            int sb = Math.Sign(off);
            bool side = swap ? Free(cb + sb, ca) && Free(cb + sb, ca + s) : Free(ca, cb + sb) && Free(ca + s, cb + sb);
            if (side) b += sb * step;
        }
    }

    void Explode(Bomb b)
    {
        bombs.Remove(b);
        Emit("boom", b.X, b.Y);
        Burn(b.X, b.Y, b.Owner);
        for (int d = 1; d <= 4; d++)
            for (int i = 1; i <= b.Range; i++)
            {
                int x = b.X + DX[d] * i, y = b.Y + DY[d] * i;
                if (grid[x, y] == 1) break;
                bool crate = grid[x, y] == 2;
                Burn(x, y, b.Owner);
                if (crate)
                {
                    grid[x, y] = 0;
                    Emit("crate", x, y);
                    if (hidden[x, y] > 0)
                    {
                        Item t = new Item();
                        t.X = x; t.Y = y; t.Kind = hidden[x, y] - 1;
                        items.Add(t);
                        hidden[x, y] = 0;
                    }
                    break;
                }
                Bomb o = BombAt(x, y);
                if (o != null) { o.Fuse = 0; break; }
            }
    }

    void Burn(int x, int y, int owner) { fire[x, y] = 0.5; fireBy[x, y] |= 1 << owner; }

    void TickMonster(Monster m, double dt)
    {
        m.Inv = Math.Max(0, m.Inv - dt);
        double sp = m.Speed;
        if (m.Kind == BOSS)
        {
            bool angry = m.Hp * 2 <= m.MaxHp;
            if (angry) sp *= 1.35;
            bossFire -= dt; bossCall -= dt;
            if (bossFire <= 0)
            {
                bossFire = (angry ? 4 : 6) - 0.5 * Chap;
                if (Chap >= 2) foreach (Player p in P) if (p.Alive) // later kings also burn a cross around every hero
                    for (int d = 1; d <= 4; d++) for (int n = 1; n <= 2; n++) if (!Warn(R(p.X) + DX[d] * n, R(p.Y) + DY[d] * n)) break;
                foreach (Player p in P) if (p.Alive)
                    for (int n = 0; n < 4; n++)
                    {
                        int x = R(p.X) + (n == 0 ? 0 : rnd.Next(-2, 3)), y = R(p.Y) + (n == 0 ? 0 : rnd.Next(-2, 3));
                        Warn(x, y);
                    }
                Emit("roar", m.X, m.Y);
            }
            if (bossCall <= 0)
            {
                bossCall = 10;
                if (mons.Count < 4) Add(Chap == 0 ? SLIME : Chap == 1 ? GHOST : Chap == 2 ? RUNNER : CHASER, m.Tx, m.Ty);
            }
        }
        if (m.Kind == BOMBER)
        {
            m.Next -= dt;
            if (m.Next <= 0)
            {
                m.Next = 4.5;
                Warn(m.Tx, m.Ty);
                for (int d = 1; d <= 4; d++) for (int n = 1; n <= 2; n++) if (!Warn(m.Tx + DX[d] * n, m.Ty + DY[d] * n)) break;
            }
        }
        if (m.Rush) sp = 2.8;
        double step = sp * dt, ex = m.Tx - m.X, ey = m.Ty - m.Y, dist = Math.Abs(ex) + Math.Abs(ey);
        if (dist <= step) { m.X = m.Tx; m.Y = m.Ty; Choose(m); }
        else if (Math.Abs(ex) > Math.Abs(ey)) m.X += Math.Sign(ex) * step;
        else m.Y += Math.Sign(ey) * step;
        if (m.Kind == BOSS && grid[R(m.X), R(m.Y)] == 2)
        {
            grid[R(m.X), R(m.Y)] = 0; // smashes crates; whatever was inside drops out
            Emit("crate", R(m.X), R(m.Y));
            if (hidden[R(m.X), R(m.Y)] > 0)
            {
                Item t = new Item();
                t.X = R(m.X); t.Y = R(m.Y); t.Kind = hidden[t.X, t.Y] - 1;
                items.Add(t);
                hidden[t.X, t.Y] = 0;
            }
        }

        if (m.Inv > 0) return;
        int by = 0, cx = R(m.X), cy = R(m.Y);
        for (int d = 0; d <= (m.Kind == BOSS ? 4 : 0); d++)
        {
            int x = cx + DX[d], y = cy + DY[d];
            if (fire[x, y] > 0 && Math.Abs(x - m.X) + Math.Abs(y - m.Y) < 0.85) by |= fireBy[x, y] & (BOSSFIRE - 1);
        }
        if (by == 0) return;
        m.Hp--; m.Inv = 1;
        if (m.Hp > 0) { Emit("hit", m.X, m.Y); return; }
        for (int i = 0; i < N; i++) if ((by & (1 << i)) != 0) P[i].Kills++;
        mons.Remove(m);
        Emit(m.Kind == BOSS ? "bossdie" : "kill", m.X, m.Y);
        if (m.Kind == BOSS) mons.Clear();
    }

    // Marks a floor tile that will burn in a moment.
    bool Warn(int x, int y)
    {
        if (x < 1 || y < 1 || x > W - 2 || y > H - 2 || grid[x, y] != 0) return false;
        foreach (Danger o in dangers) if (o.X == x && o.Y == y) return true;
        Danger g = new Danger();
        g.X = x; g.Y = y; g.T = 1.4;
        dangers.Add(g);
        return true;
    }

    // Direction of a hero in a straight, open line, 0 if none.
    int Sees(Monster m)
    {
        for (int d = 1; d <= 4; d++)
            for (int n = 1; n <= 6; n++)
            {
                int x = m.Tx + DX[d] * n, y = m.Ty + DY[d] * n;
                if (!CanGo(m, x, y)) break;
                foreach (Player p in P) if (p.Alive && R(p.X) == x && R(p.Y) == y) return d;
            }
        return 0;
    }

    bool CanGo(Monster m, int x, int y)
    {
        if (grid[x, y] == 1 || BombAt(x, y) != null) return false;
        return grid[x, y] == 0 || m.Kind == GHOST && x > 0 || m.Kind == BOSS;
    }

    void Choose(Monster m)
    {
        int dir = 0;
        double hunt = m.Kind == CHASER ? 0.7 : m.Kind == BOSS ? 0.6 : m.Kind == TANK ? 0.4 : m.Kind == GHOST || m.Kind == BOMBER ? 0.25 : 0;
        if (m.Kind == RUNNER) { dir = Sees(m); m.Rush = dir > 0; }
        if (dir == 0 && rnd.NextDouble() < hunt) dir = Path(m);
        if (dir == 0)
        {
            List<int> o = new List<int>();
            int back = m.Dir == 0 ? 0 : (m.Dir + 1) % 4 + 1;
            for (int d = 1; d <= 4; d++)
                if (d != back && CanGo(m, m.Tx + DX[d], m.Ty + DY[d])) { o.Add(d); if (d == m.Dir) { o.Add(d); o.Add(d); } }
            if (o.Count > 0) dir = o[rnd.Next(o.Count)];
            else if (back > 0 && CanGo(m, m.Tx + DX[back], m.Ty + DY[back])) dir = back;
        }
        m.Dir = dir;
        m.Tx += DX[dir]; m.Ty += DY[dir];
    }

    // First step of the shortest way to the nearest standing player, 0 if farther than 9 tiles.
    int Path(Monster m)
    {
        int[,] first = new int[W, H];
        Queue<int[]> q = new Queue<int[]>();
        q.Enqueue(new int[] { m.Tx, m.Ty, 0, 0 });
        first[m.Tx, m.Ty] = 9;
        while (q.Count > 0)
        {
            int[] c = q.Dequeue();
            foreach (Player p in P) if (p.Alive && R(p.X) == c[0] && R(p.Y) == c[1]) return c[2];
            if (c[3] >= 9) continue;
            for (int d = 1; d <= 4; d++)
            {
                int x = c[0] + DX[d], y = c[1] + DY[d];
                if (first[x, y] != 0 || !CanGo(m, x, y)) continue;
                int f = c[2] == 0 ? d : c[2];
                first[x, y] = f;
                q.Enqueue(new int[] { x, y, f, c[3] + 1 });
            }
        }
        return 0;
    }

    void CheckHurt(Player p, int idx)
    {
        if (p.Inv > 0) return;
        int x = R(p.X), y = R(p.Y);
        // Your own bombs, rivals and monsters burn you; a partner's bomb never does.
        int safe = 0;
        for (int i = 0; i < N; i++) if (i != idx && Friends(P[i], p)) safe |= 1 << i;
        bool hurt = fire[x, y] > 0 && (fireBy[x, y] & ~safe) != 0;
        foreach (Monster m in mons)
        {
            double dx = m.X - p.X, dy = m.Y - p.Y, r = m.Kind == BOSS ? 0.9 : 0.6;
            if (dx * dx + dy * dy < r * r) hurt = true;
        }
        if (!hurt) return;
        p.Inv = 2;
        if (p.Shield) { p.Shield = false; Emit("block", p.X, p.Y); return; }
        p.Hp--;
        if (p.Hp > 0) { Emit("ouch", p.X, p.Y); return; }
        p.Hp = 0; p.Down = true; p.Revive = 0;
        Emit("down", p.X, p.Y);
    }

    static int B(bool b) { return b ? 1 : 0; }
    static int C(double v) { return (int)Math.Round(v * 100); }

    string State()
    {
        StringBuilder s = new StringBuilder(1500);
        s.Append("\"ph\":\"").Append(phase).Append("\",\"pz\":").Append(B(paused)).Append(",\"lv\":").Append(level).Append(",\"tm\":").Append(C(Math.Max(0, timer)));
        s.Append(",\"md\":").Append(teams ? 2 : B(versus)).Append(",\"cp\":").Append(chapter).Append(",\"cs\":").Append(B(CanStart()));
        s.Append(",\"vs\":").Append(B(versus)).Append(",\"wi\":").Append(winner).Append(",\"rt\":").Append((int)Math.Ceiling(Math.Max(0, left)));
        s.Append(",\"p\":[");
        for (int i = 0; i < N; i++)
        {
            Player p = P[i];
            if (i > 0) s.Append(',');
            s.Append("{\"on\":").Append(B(p.On)).Append(",\"in\":").Append(B(p.In)).Append(",\"ch\":").Append(p.Ch).Append(",\"kid\":").Append(B(p.Kid)).Append(",\"rd\":").Append(B(p.Ready));
            s.Append(",\"x\":").Append(C(p.X)).Append(",\"y\":").Append(C(p.Y)).Append(",\"d\":").Append(p.Dir).Append(",\"mv\":").Append(B(p.Moving));
            s.Append(",\"hp\":").Append(p.Hp).Append(",\"mx\":").Append(p.MaxHp).Append(",\"b\":").Append(p.Bombs).Append(",\"r\":").Append(p.Range);
            s.Append(",\"sh\":").Append(B(p.Shield)).Append(",\"dn\":").Append(B(p.Down)).Append(",\"iv\":").Append(C(p.Inv)).Append(",\"rv\":").Append(C(p.Revive)).Append(",\"k\":").Append(p.Kills).Append(",\"wn\":").Append(teams ? teamWins[p.Team] : p.Wins).Append(",\"tm\":").Append(p.Team).Append('}');
        }
        s.Append(']');
        if (phase != "lobby")
        {
            s.Append(",\"w\":").Append(W).Append(",\"h\":").Append(H).Append(",\"g\":\"");
            for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) s.Append(grid[x, y]);
            s.Append("\",\"f\":\"");
            for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) s.Append(fire[x, y] <= 0 ? 0 : (fireBy[x, y] & (BOSSFIRE - 1)) != 0 ? 1 : 2);
            s.Append("\",\"b\":[");
            for (int i = 0; i < bombs.Count; i++) { if (i > 0) s.Append(','); s.Append('[').Append(bombs[i].X).Append(',').Append(bombs[i].Y).Append(',').Append(C(bombs[i].Fuse)).Append(',').Append(bombs[i].Owner).Append(']'); }
            s.Append("],\"i\":[");
            for (int i = 0; i < items.Count; i++) { if (i > 0) s.Append(','); s.Append('[').Append(items[i].X).Append(',').Append(items[i].Y).Append(',').Append(items[i].Kind).Append(']'); }
            s.Append("],\"z\":[");
            for (int i = 0; i < dangers.Count; i++) { if (i > 0) s.Append(','); s.Append('[').Append(dangers[i].X).Append(',').Append(dangers[i].Y).Append(']'); }
            if (versus && left < 2) // warn about the next walls
                for (int i = 0; i < 4 && i < closing.Count; i++) { if (i > 0) s.Append(','); s.Append('[').Append(closing[i] / 100).Append(',').Append(closing[i] % 100).Append(']'); }
            s.Append("],\"m\":[");
            for (int i = 0; i < mons.Count; i++)
            {
                Monster m = mons[i];
                if (i > 0) s.Append(',');
                s.Append('[').Append(m.Id).Append(',').Append(m.Kind).Append(',').Append(C(m.X)).Append(',').Append(C(m.Y)).Append(',').Append(m.Hp).Append(',').Append(m.MaxHp).Append(',').Append(C(m.Inv)).Append(',').Append(B(m.Rush)).Append(']');
            }
            s.Append(']');
        }
        s.Append(",\"e\":[");
        for (int i = 0; i < evs.Count; i++) { if (i > 0) s.Append(','); s.Append('[').Append(evs[i].Id).Append(",\"").Append(evs[i].Name).Append("\",").Append(evs[i].X).Append(',').Append(evs[i].Y).Append(']'); }
        return s.Append("]}").ToString();
    }
}
