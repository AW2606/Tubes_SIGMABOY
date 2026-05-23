using System;
using System.Linq;
using System.Drawing;
using System.Collections.Generic;
using Robocode.TankRoyale.BotApi;
using Robocode.TankRoyale.BotApi.Events;

// ============================================================
// WallPredator — Alt-3
// ------------------------------------------------------------
// HEURISTIC (GREEDY):
//   Setiap tick, evaluasi N titik kandidat di sepanjang dinding.
//   Pilih posisi yang meminimalkan "exposure angle" dari semua
//   musuh hidup SAMBIL memaksimalkan "firing angle coverage"
//   ke musuh-musuh tersebut.
//
//   score = firing_coverage - exposure_penalty - wall_corner_risk
//
//   Filosofi: predator di pojok — kita lihat semua musuh,
//   tapi musuh hanya bisa tembak kita dari satu arah.
//   Seperti sniper yang memilih posisi tembak terbaik.
//
// MOVEMENT  : Greedy wall-position selection
// TARGETING : Circular prediction (GF-inspired simplified)
// FIRE CTL  : Aggressive when exposure low, conservative when high
// EVASION   : Wall-slide (geser di sepanjang dinding)
// ============================================================

public class WallPredator : Bot
{
    // ── Tuning ──────────────────────────────────────────────
    // Wall positioning
    const int    WALL_CANDIDATES  = 40;    // titik kandidat di dinding
    const double WALL_MARGIN      = 45.0;  // jarak dari dinding
    const double DEST_THRESHOLD   = 30.0;  // update dest jika beda > ini
    const double WALL_SLIDE_SPEED = 150.0; // jarak geser per perintah

    // Scoring weights
    const double W_FIRING_COVER   = 2.0;   // bonus: bisa bidik musuh dari sini
    const double W_EXPOSURE       = 3.0;   // penalti: musuh bisa bidik kita dari sini
    const double W_CORNER_TRAP    = 1.5;   // penalti: terlalu di pojok (terjebak)
    const double W_PROXIMITY      = 0.5;   // bonus: dekat ke target untuk damage

    // Fire control
    const double MIN_FP           = 0.1;
    const double MAX_FP           = 3.0;
    const double GUN_ALIGN_DEG    = 4.0;   // lebih ketat — sniper harus akurat
    const double LOW_EXPOSURE_FP  = 3.0;   // exposure rendah → tembak keras
    const double HIGH_EXPOSURE_FP = 1.0;   // exposure tinggi → tembak ringan
    const double EXPOSURE_THRESH  = 60.0;  // derajat — threshold exposure

    // Circular prediction
    const double CP_AV_EMA        = 0.25;  // lebih smooth untuk sniper
    const int    CP_MAX_ITER      = 100;

    // Radar
    const double RADAR_SWING      = 2.0;

    // Survival
    const double ENERGY_CRIT      = 15.0;

    // ── State ────────────────────────────────────────────────
    readonly Random _rng = new Random();
    readonly Dictionary<int, PredatorTarget> _targets = new Dictionary<int, PredatorTarget>();

    int    _targetId     = -1;
    double _destX, _destY;
    double _myExposure   = 180.0; // current exposure angle (degrees)
    bool   _survival     = false;

    // ── Boot ────────────────────────────────────────────────
    static void Main(string[] args) => new WallPredator().Start();
    WallPredator() : base(BotInfo.FromFile("WallPredator.json")) { }

    // ── Round init ───────────────────────────────────────────
    public override void Run()
    {
        BodyColor   = Color.FromArgb(0x00, 0x1A, 0x00);
        TurretColor = Color.FromArgb(0x00, 0x40, 0x00);
        RadarColor  = Color.FromArgb(0x00, 0xFF, 0x66);
        BulletColor = Color.FromArgb(0xAA, 0xFF, 0x00);
        ScanColor   = Color.FromArgb(0x00, 0xFF, 0x66);
        TracksColor = Color.FromArgb(0x00, 0x0D, 0x00);
        GunColor    = Color.FromArgb(0x00, 0x66, 0x22);

        AdjustGunForBodyTurn   = true;
        AdjustRadarForGunTurn  = true;
        AdjustRadarForBodyTurn = true;

        _targets.Clear();
        _targetId   = -1;
        _destX      = WALL_MARGIN;
        _destY      = ArenaHeight / 2.0;
        _myExposure = 180.0;
        _survival   = false;

        SetTurnRadarRight(double.PositiveInfinity);
    }

    // ── Tick ────────────────────────────────────────────────
    public override void OnTick(TickEvent e)
    {
        _survival = Energy < ENERGY_CRIT;
        SelectTarget();

        // Greedy: cari posisi dinding terbaik
        UpdateWallPosition();

        // Navigasi ke posisi terpilih
        NavigateTo(_destX, _destY);

        // Radar fallback
        if (_targetId < 0)
            SetTurnRadarRight(double.PositiveInfinity);
    }

    // ── GREEDY CORE: pilih posisi dinding terbaik ────────────
    private void UpdateWallPosition()
    {
        List<(double x, double y)> candidates = GenerateWallCandidates();

        double bestScore = double.NegativeInfinity;
        double bestX     = _destX, bestY = _destY;

        foreach (var (cx, cy) in candidates)
        {
            double score = ScoreWallPosition(cx, cy);
            if (score > bestScore)
            {
                bestScore = score;
                bestX     = cx;
                bestY     = cy;
            }
        }

        // Hanya update jika posisi baru cukup berbeda (hindari oscillasi)
        double distToBest = Math.Sqrt((bestX-_destX)*(bestX-_destX)+(bestY-_destY)*(bestY-_destY));
        if (distToBest > DEST_THRESHOLD)
        {
            _destX = bestX;
            _destY = bestY;
        }
    }

    // ── Generate candidate positions di tepi dinding ────────
    private List<(double x, double y)> GenerateWallCandidates()
    {
        var pts  = new List<(double, double)>();
        double w = ArenaWidth, h = ArenaHeight;
        double m = WALL_MARGIN;

        // Distribusikan kandidat secara merata di 4 sisi dinding
        int perSide = WALL_CANDIDATES / 4;
        double step;

        // Sisi bawah (y = margin)
        step = (w - 2 * m) / (perSide - 1);
        for (int i = 0; i < perSide; i++)
            pts.Add((m + i * step, m));

        // Sisi atas (y = h - margin)
        for (int i = 0; i < perSide; i++)
            pts.Add((m + i * step, h - m));

        // Sisi kiri (x = margin)
        step = (h - 2 * m) / (perSide - 1);
        for (int i = 0; i < perSide; i++)
            pts.Add((m, m + i * step));

        // Sisi kanan (x = w - margin)
        for (int i = 0; i < perSide; i++)
            pts.Add((w - m, m + i * step));

        return pts;
    }

    // ── Scoring: greedy objective function ──────────────────
    private double ScoreWallPosition(double cx, double cy)
    {
        if (_targets.Count == 0) return 0;

        // 1. Firing coverage: total sudut ke semua musuh dari posisi ini
        //    Makin besar = makin mudah bidik semua musuh
        double firingCover = 0;
        foreach (var kv in _targets)
        {
            if (!kv.Value.Alive) continue;
            double dist = Math.Sqrt((cx-kv.Value.X)*(cx-kv.Value.X)
                                   +(cy-kv.Value.Y)*(cy-kv.Value.Y));
            // Bonus inverse distance (lebih dekat = lebih baik untuk damage)
            firingCover += W_PROXIMITY * 500.0 / (dist + 1.0);
        }

        // 2. Exposure: sudut paparan ke musuh paling berbahaya
        //    (worst case: dari sudut mana musuh bisa paling mudah bidik kita)
        double maxExposure = 0;
        foreach (var kv in _targets)
        {
            if (!kv.Value.Alive) continue;
            // Sudut dari posisi kandidat ke musuh
            double angleToEnemy = Math.Atan2(kv.Value.Y - cy, kv.Value.X - cx)
                                  * 180.0 / Math.PI;
            // Exposure dihitung dari komponen wall-facing angle
            // Di tepi dinding, kita hanya terekspos dari arah dalam arena
            double wallNormalAngle = GetWallNormalAngle(cx, cy);
            double relAngle        = Math.Abs(NormAngle(angleToEnemy - wallNormalAngle));
            // Makin kecil relAngle = musuh lebih "di depan" kita = exposure lebih tinggi
            double exposure = Math.Max(0, 90.0 - relAngle);
            maxExposure = Math.Max(maxExposure, exposure);
        }
        _myExposure = maxExposure; // simpan untuk fire control

        // 3. Corner trap penalty: posisi di sudut arena = sulit kabur
        double cornerPenalty = 0;
        double tCorner = Math.Min(
            Math.Min(cx - WALL_MARGIN, ArenaWidth  - WALL_MARGIN - cx),
            Math.Min(cy - WALL_MARGIN, ArenaHeight - WALL_MARGIN - cy)
        );
        if (tCorner < 60) cornerPenalty = W_CORNER_TRAP * (60 - tCorner);

        double score = W_FIRING_COVER * firingCover
                     - W_EXPOSURE     * maxExposure
                     - cornerPenalty;

        // 4. Survival mode: sangat jauh dari semua musuh
        if (_survival)
        {
            double minDist = _targets.Values
                .Where(t => t.Alive)
                .Select(t => Math.Sqrt((cx-t.X)*(cx-t.X)+(cy-t.Y)*(cy-t.Y)))
                .DefaultIfEmpty(0)
                .Min();
            score += minDist * 0.01;
        }

        return score;
    }

    // ── Navigation ke wall position ──────────────────────────
    private void NavigateTo(double tx, double ty)
    {
        double dist    = Math.Sqrt((tx-X)*(tx-X)+(ty-Y)*(ty-Y));
        if (dist < 15) return; // sudah di posisi

        double bearing = NormalizeRelativeAngle(BearingTo(tx, ty));

        // Jika belok banyak → lebih efisien mundur
        if (Math.Abs(bearing) > 90)
        {
            SetTurnRight(NormalizeRelativeAngle(bearing + 180));
            SetForward(-Math.Min(dist, WALL_SLIDE_SPEED));
        }
        else
        {
            SetTurnRight(bearing);
            SetForward(Math.Min(dist, WALL_SLIDE_SPEED));
        }
    }

    // ── Fire control berdasarkan exposure ───────────────────
    private double CalcFirepower(double dist)
    {
        if (_survival) return 0.5;

        // Greedy: exposure rendah → kita aman → tembak keras
        // Exposure tinggi → kita dalam bahaya → tembak ringan agar hemat
        double fp;
        if (_myExposure < EXPOSURE_THRESH * 0.5)
            fp = LOW_EXPOSURE_FP;    // sangat aman → max damage
        else if (_myExposure < EXPOSURE_THRESH)
            fp = (LOW_EXPOSURE_FP + HIGH_EXPOSURE_FP) / 2.0; // sedang
        else
            fp = HIGH_EXPOSURE_FP;   // berbahaya → hemat

        // Clamp distance-based: jika sangat jauh, tembak lebih ringan agar cepat
        if (dist > 400) fp = Math.Min(fp, 1.5);

        return Math.Max(MIN_FP, Math.Min(MAX_FP, fp));
    }

    // ── Circular prediction (simplified GF) ─────────────────
    private void CircularPredict(PredatorTarget tgt, double bulletSpeed,
                                  out double px, out double py)
    {
        px = tgt.X; py = tgt.Y;
        double dir = tgt.DirRad;
        double spd = tgt.Speed;
        double av  = tgt.AvRad;

        for (int t = 1; t < CP_MAX_ITER; t++)
        {
            double d = Math.Sqrt((px-X)*(px-X)+(py-Y)*(py-Y));
            if (t * bulletSpeed >= d) break;
            dir += av;
            px  += spd * Math.Cos(dir);
            py  += spd * Math.Sin(dir);
        }
    }

    // ── Wall normal angle (arah dari dinding ke tengah arena) 
    private double GetWallNormalAngle(double cx, double cy)
    {
        double distL = cx;
        double distR = ArenaWidth  - cx;
        double distB = cy;
        double distT = ArenaHeight - cy;
        double minD  = Math.Min(Math.Min(distL, distR), Math.Min(distB, distT));

        if (minD == distL) return 0;    // kiri → normal ke kanan (0°)
        if (minD == distR) return 180;  // kanan → normal ke kiri (180°)
        if (minD == distB) return 90;   // bawah → normal ke atas (90°)
        return 270;                      // atas → normal ke bawah (270°)
    }

    // ── Normalize angle to [-180, 180] ──────────────────────
    static double NormAngle(double a)
    {
        while (a >  180) a -= 360;
        while (a < -180) a += 360;
        return a;
    }

    // ── Target selection ─────────────────────────────────────
    private void SelectTarget()
    {
        double best = double.NegativeInfinity;
        int    id   = -1;

        foreach (var kv in _targets)
        {
            if (!kv.Value.Alive) continue;
            double dist  = DistanceTo(kv.Value.X, kv.Value.Y);
            // WallPredator prioritas: yang bisa kita bidik dari posisi dinding
            double score = 1.0 / (dist + 1.0) + 0.8 / (kv.Value.Energy + 1.0);
            if (kv.Key == _targetId) score += 0.4; // kontinuitas
            if (score > best) { best = score; id = kv.Key; }
        }
        _targetId = id;
    }

    // ── Events ───────────────────────────────────────────────
    public override void OnScannedBot(ScannedBotEvent e)
    {
        if (!_targets.TryGetValue(e.ScannedBotId, out PredatorTarget tgt))
        {
            tgt = new PredatorTarget();
            _targets[e.ScannedBotId] = tgt;
        }
        tgt.Update(e, CP_AV_EMA);

        // Radar lock
        if (e.ScannedBotId == _targetId || _targetId < 0)
        {
            _targetId = e.ScannedBotId;
            SetTurnRadarLeft(RadarBearingTo(e.X, e.Y) * RADAR_SWING);
        }

        // Hanya tembak target utama
        if (e.ScannedBotId != _targetId) return;

        double dist = DistanceTo(e.X, e.Y);
        double fp   = CalcFirepower(dist);
        double bs   = CalcBulletSpeed(fp);

        double px, py;
        CircularPredict(tgt, bs, out px, out py);
        px = Math.Max(20, Math.Min(ArenaWidth  - 20, px));
        py = Math.Max(20, Math.Min(ArenaHeight - 20, py));

        SetTurnGunLeft(GunBearingTo(px, py));

        bool aligned = Math.Abs(GunTurnRemaining) <= GUN_ALIGN_DEG;
        if (GunHeat == 0 && aligned && Energy > fp + 0.1)
            SetFire(fp);
    }

    public override void OnHitByBullet(HitByBulletEvent e)
    {
        // Wall-slide evasion: geser sepanjang dinding
        double wallSlide = NormalizeRelativeAngle(CalcBearing(e.Bullet.Direction)) + 90;
        SetTurnRight(wallSlide);
        SetForward(WALL_SLIDE_SPEED * (_rng.Next(2) == 0 ? 1 : -1));
    }

    public override void OnHitWall(HitWallEvent e)
    {
        SetBack(30);
        SetTurnRight(45);
    }

    public override void OnHitBot(HitBotEvent e)
    {
        if (_targets.TryGetValue(e.VictimId, out PredatorTarget t) && t.Energy < 8)
            SetForward(40);
        else
            SetBack(50);
    }

    public override void OnBotDeath(BotDeathEvent e)
    {
        if (_targets.TryGetValue(e.VictimId, out PredatorTarget t)) t.Alive = false;
        if (e.VictimId == _targetId) _targetId = -1;
    }
}

// ── Predator target data ─────────────────────────────────────
public class PredatorTarget
{
    public double X, Y, Energy, Speed, DirRad, AvRad;
    public bool   Alive = true;
    double _prevDir = double.NaN;

    public void Update(ScannedBotEvent e, double alpha)
    {
        X      = e.X;
        Y      = e.Y;
        Energy = e.Energy;
        Speed  = e.Speed;

        double newDir = e.Direction * Math.PI / 180.0;
        if (!double.IsNaN(_prevDir))
        {
            double delta = newDir - _prevDir;
            while (delta >  Math.PI) delta -= 2 * Math.PI;
            while (delta < -Math.PI) delta += 2 * Math.PI;
            AvRad = alpha * delta + (1 - alpha) * AvRad;
        }
        _prevDir = newDir;
        DirRad   = newDir;
    }
}