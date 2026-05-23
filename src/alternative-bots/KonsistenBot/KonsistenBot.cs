using System;
using System.Linq;
using System.Drawing;
using System.Collections.Generic;
using Robocode.TankRoyale.BotApi;
using Robocode.TankRoyale.BotApi.Events;

// ============================================================
// KonsistenBot — Bot Utama (v4 — Bug Fixed)
// ------------------------------------------------------------
// FIXED v4:
//   [FIX-1] Radar lock: SetTurnRadarLeft(∞ * NormalizeRelativeAngle(bearing))
//           Sebelumnya: SetTurnRadarLeft(RadarBearingTo() * 2.5) — kalau
//           bearing negatif, radar lari ke arah salah.
//
//   [FIX-2] GunHeat <= 0, bukan == 0 (floating point).
//
//   [FIX-3] _destX/_destY lazy-init di OnTick tick pertama.
//           X,Y belum valid saat Run() dipanggil.
//
//   [FIX-4] SAG evasion: NormalizeRelativeAngle(perpAngle) sebelum
//           SetTurnRight — perpAngle bisa sampai ±270 tanpa normalize.
//
//   [FIX-5] OnHitByBullet: NormalizeRelativeAngle(perp) sebelum
//           SetTurnRight.
//
//   [FIX-6] UpdateAntiGravity: hasil sudut saat abs(bear)>90
//           di-normalize sebelum SetTurnRight.
//
//   [FIX-7] EnemyInfo.Energy default = 100 (bukan 0) untuk
//           mencegah false energy-drop di scan pertama.
//
//   [FIX-8] GUN_ALIGN_DEG dinaikkan dari 5→10 agar tidak terlalu
//           ketat dan gun lebih sering bisa menembak.
//
//   [FIX-9] AimAndFire: pakai GunBearingTo(px,py) langsung untuk
//           cek alignment, bukan GunTurnRemaining yang baru valid
//           tick berikutnya.
// ============================================================

public class KonsistenBot : Bot
{
    // ── Tuning ──────────────────────────────────────────────
    const double MIN_FP              = 0.1;
    const double MAX_FP              = 3.0;
    const double GUN_ALIGN_DEG       = 10.0;   // [FIX-8] was 5.0
    const double ENERGY_SAFE         = 30.0;
    const double ENERGY_CRITICAL     = 15.0;
    const double FP_DIST_NEAR        = 150.0;
    const double FP_DIST_FAR         = 400.0;

    const double RAM_ENERGY_THRESH   = 8.0;
    const double RAM_DIST_THRESH     = 90.0;

    const double SAG_BASE            = 80.0;
    const double SAG_FP_SCALE        = 25.0;
    const int    SAG_LOCK_TURNS      = 6;

    const double WALL_MARGIN         = 35.0;
    const double GRAV_ENEMY          = 500.0;
    const double GRAV_BULLET         = 200.0;
    const double GRAV_CORNER         = 150.0;
    const double GRAV_JITTER         = 10.0;
    const double MIN_RADIUS          = 140.0;
    const double MAX_RADIUS          = 340.0;
    const int    GRAV_POINTS         = 48;
    const double DEST_IMPROVE_RATIO  = 0.88;

    const double AV_EMA              = 0.35;
    const int    PREDICT_MAX_ITER    = 90;

    const double W_DIST              = 1.2;
    const double W_HP                = 0.5;
    const double W_KILL              = 3.0;

    // ── State ────────────────────────────────────────────────
    readonly Random _rng = new Random();
    readonly Dictionary<int, EnemyInfo> _enemies = new Dictionary<int, EnemyInfo>();
    readonly List<DangerBullet> _bullets          = new List<DangerBullet>();

    int    _targetId    = -1;
    double _destX       = -1;   // [FIX-3] -1 = belum diinit
    double _destY       = -1;
    int    _sagLock     = 0;
    bool   _survival    = false;

    int    _bulletsFired    = 0;
    int    _bulletsHit      = 0;
    int    _bulletsHitWall  = 0;

    // ── Boot ────────────────────────────────────────────────
    static void Main(string[] args) => new KonsistenBot().Start();
    KonsistenBot() : base(BotInfo.FromFile("KonsistenBot.json")) { }

    // ── Round start ─────────────────────────────────────────
    public override void Run()
    {
        BodyColor   = Color.FromArgb(0x0A, 0x14, 0x28);
        TurretColor = Color.FromArgb(0x1C, 0x2E, 0x4A);
        RadarColor  = Color.FromArgb(0x00, 0xC8, 0xFF);
        BulletColor = Color.FromArgb(0xFF, 0xD7, 0x00);
        ScanColor   = Color.FromArgb(0x00, 0xC8, 0xFF);
        TracksColor = Color.FromArgb(0x05, 0x09, 0x10);
        GunColor    = Color.FromArgb(0x3A, 0x50, 0x70);

        AdjustGunForBodyTurn   = true;
        AdjustRadarForGunTurn  = true;
        AdjustRadarForBodyTurn = true;

        _enemies.Clear();
        _bullets.Clear();
        _targetId       = -1;
        _sagLock        = 0;
        _survival       = false;
        _destX          = -1;   // [FIX-3] lazy-init
        _destY          = -1;
        _bulletsFired   = 0;
        _bulletsHit     = 0;
        _bulletsHitWall = 0;

        SetTurnRadarRight(double.PositiveInfinity);
    }

    // ── Tick ────────────────────────────────────────────────
    public override void OnTick(TickEvent e)
    {
        // [FIX-3] Lazy-init: X,Y valid mulai tick pertama
        if (_destX < 0) { _destX = X; _destY = Y; }

        AdvanceBullets();

        _survival = Energy < ENERGY_CRITICAL;

        SelectTarget();

        if (_sagLock > 0)
            _sagLock--;
        else
            UpdateAntiGravity();

        if (_targetId < 0)
            SetTurnRadarRight(double.PositiveInfinity);
    }

    // ── Scanned bot ─────────────────────────────────────────
    public override void OnScannedBot(ScannedBotEvent e)
    {
        if (!_enemies.TryGetValue(e.ScannedBotId, out EnemyInfo info))
        {
            info = new EnemyInfo();
            _enemies[e.ScannedBotId] = info;
        }

        double prevEnergy = info.Energy;
        info.Update(e, AV_EMA);

        // Deteksi musuh menembak via energy drop
        double drop = prevEnergy - e.Energy;
        if (drop > 0.09 && drop <= MAX_FP)
        {
            // Daftarkan bahaya peluru (arah: dari musuh ke kita)
            double dirToUs = (DirectionTo(e.X, e.Y) + 180.0 + 360.0) % 360.0;
            _bullets.Add(new DangerBullet
            {
                X   = e.X,
                Y   = e.Y,
                Spd = CalcBulletSpeed(drop),
                Dir = dirToUs,
                Pwr = drop
            });

            // SAG evasion — hanya jika tidak sedang evade
            if (_sagLock == 0)
            {
                double bearing  = NormalizeRelativeAngle(BearingTo(e.X, e.Y));
                double side     = _rng.Next(2) == 0 ? 90.0 : -90.0;
                // [FIX-4] Normalize perpAngle sebelum SetTurnRight
                double perpAngle = NormalizeRelativeAngle(bearing + side);
                double strafeDist = SAG_BASE + drop * SAG_FP_SCALE;
                if (_survival) strafeDist *= 0.6;

                SetTurnRight(perpAngle);
                SetForward(strafeDist);
                _sagLock = SAG_LOCK_TURNS;
            }
        }

        // [FIX-1] Radar lock: arah yang benar dengan infinity trick
        if (e.ScannedBotId == _targetId || _targetId < 0)
        {
            _targetId = e.ScannedBotId;
            double rb = NormalizeRelativeAngle(RadarBearingTo(e.X, e.Y));
            SetTurnRadarLeft(double.PositiveInfinity * rb);
        }

        if (e.ScannedBotId != _targetId) return;

        AimAndFire(e, info);
    }

    // ── Aim & fire ──────────────────────────────────────────
    private void AimAndFire(ScannedBotEvent e, EnemyInfo info)
    {
        double dist = DistanceTo(e.X, e.Y);

        // Ram opportunist
        if (e.Energy <= RAM_ENERGY_THRESH && dist <= RAM_DIST_THRESH && !_survival)
        {
            double ramBearing = NormalizeRelativeAngle(BearingTo(e.X, e.Y));
            SetTurnRight(ramBearing);
            SetForward(dist + 30);
            _sagLock = SAG_LOCK_TURNS;
            return;
        }

        double fp          = CalcFirepower(e, dist);
        double bulletSpeed = CalcBulletSpeed(fp);

        double px, py;
        PredictPosition(e, info, bulletSpeed, out px, out py);

        px = ReflectClamp(px, WALL_MARGIN, ArenaWidth  - WALL_MARGIN);
        py = ReflectClamp(py, WALL_MARGIN, ArenaHeight - WALL_MARGIN);

        // Putar gun ke prediksi
        double gunTurn = GunBearingTo(px, py);
        SetTurnGunLeft(gunTurn);

        // [FIX-2] GunHeat <= 0, bukan == 0
        // [FIX-9] Cek alignment dari GunBearingTo langsung (bukan GunTurnRemaining)
        bool aligned = Math.Abs(GunBearingTo(px, py)) <= GUN_ALIGN_DEG;
        if (GunHeat <= 0 && aligned)
        {
            if (_survival) fp = Math.Min(fp, 1.0);
            SetFire(fp);
        }
    }

    // ── Firepower: kill-shot + energy budget ─────────────────
    private double CalcFirepower(ScannedBotEvent e, double dist)
    {
        double fp;

        if (dist < FP_DIST_NEAR)
            fp = MAX_FP;
        else if (dist > FP_DIST_FAR)
            fp = 1.0;
        else
        {
            double t = (dist - FP_DIST_NEAR) / (FP_DIST_FAR - FP_DIST_NEAR);
            fp = MAX_FP - t * (MAX_FP - 1.0);
        }

        // Kill-shot
        if (e.Energy > 0 && e.Energy < 14.2)
        {
            for (double kfp = MIN_FP; kfp <= MAX_FP; kfp += 0.1)
            {
                double dmg = 4 * kfp + (kfp > 1 ? 2 * (kfp - 1) : 0);
                if (dmg >= e.Energy) { fp = kfp; break; }
            }
        }

        // Energy budget
        if (Energy - fp < ENERGY_SAFE && Energy > ENERGY_CRITICAL)
            fp = Math.Max(MIN_FP, Energy - ENERGY_SAFE);

        // Adaptive akurasi
        if (_bulletsFired > 10)
        {
            double accuracy = (double)_bulletsHit / _bulletsFired;
            if (accuracy < 0.2 && fp > 2.0) fp = 2.0;
        }

        return Math.Max(MIN_FP, Math.Min(MAX_FP, fp));
    }

    // ── Angular velocity prediction ──────────────────────────
    private void PredictPosition(ScannedBotEvent e, EnemyInfo info,
                                  double bulletSpeed, out double px, out double py)
    {
        px = e.X; py = e.Y;
        double dir = info.DirRad;
        double spd = e.Speed;
        double av  = info.AvRad;

        for (int t = 1; t < PREDICT_MAX_ITER; t++)
        {
            double bulletTravel = t * bulletSpeed;
            double curDist      = Math.Sqrt((px - X) * (px - X) + (py - Y) * (py - Y));
            if (bulletTravel >= curDist) break;
            dir += av;
            px  += spd * Math.Cos(dir);
            py  += spd * Math.Sin(dir);
        }
    }

    // ── Anti-gravity movement ────────────────────────────────
    private void UpdateAntiGravity()
    {
        int    alive   = _enemies.Values.Count(en => en.Alive);
        double danger  = Math.Min(_bullets.Count, 8);
        double radius  = MIN_RADIUS
                       + (MAX_RADIUS - MIN_RADIUS) * (danger / (danger + 4.0));
        if (alive <= 1) radius *= 0.65;

        double bestX  = _destX, bestY = _destY;
        double bestG  = ComputeGravity(_destX, _destY);
        double step   = 2 * Math.PI / GRAV_POINTS;

        for (int i = 0; i < GRAV_POINTS; i++)
        {
            double th = step * i + _rng.NextDouble() * step * 0.3;
            double cx = X + radius * Math.Cos(th);
            double cy = Y + radius * Math.Sin(th);

            if (cx < WALL_MARGIN || cx > ArenaWidth  - WALL_MARGIN ||
                cy < WALL_MARGIN || cy > ArenaHeight - WALL_MARGIN) continue;

            double g = ComputeGravity(cx, cy);
            if (g < bestG) { bestG = g; bestX = cx; bestY = cy; }
        }

        if (bestG < ComputeGravity(_destX, _destY) * DEST_IMPROVE_RATIO)
        {
            _destX = bestX;
            _destY = bestY;
        }

        double bear     = NormalizeRelativeAngle(BearingTo(_destX, _destY));
        double moveDist = DistanceTo(_destX, _destY);

        if (Math.Abs(bear) > 90)
        {
            // [FIX-6] Normalize hasil sudut saat reverse
            double reverseBear = NormalizeRelativeAngle(bear - Math.Sign(bear) * 180.0);
            SetTurnRight(reverseBear);
            SetForward(-moveDist);
        }
        else
        {
            SetTurnRight(bear);
            SetForward(moveDist);
        }
    }

    // ── Gravity field ────────────────────────────────────────
    private double ComputeGravity(double cx, double cy)
    {
        double g = 0;

        foreach (var kv in _enemies)
        {
            if (!kv.Value.Alive) continue;
            double d2 = D2(cx, cy, kv.Value.X, kv.Value.Y) + 1e-6;
            double w  = 0.5 + kv.Value.Energy / 100.0;
            g += GRAV_ENEMY * w / d2;
        }

        foreach (var b in _bullets)
        {
            double bRad = b.Dir * Math.PI / 180.0;
            double lx2  = b.X + Math.Cos(bRad) * 9999;
            double ly2  = b.Y + Math.Sin(bRad) * 9999;
            double ld   = LinePointDist(cx, cy, b.X, b.Y, lx2, ly2);
            g += GRAV_BULLET * b.Pwr / (ld * ld + 1.0);
        }

        g += GRAV_CORNER / (D2(cx, cy, 0,          0)          + 1.0);
        g += GRAV_CORNER / (D2(cx, cy, ArenaWidth,  0)          + 1.0);
        g += GRAV_CORNER / (D2(cx, cy, 0,          ArenaHeight) + 1.0);
        g += GRAV_CORNER / (D2(cx, cy, ArenaWidth,  ArenaHeight)+ 1.0);

        g += _rng.NextDouble() * GRAV_JITTER;

        return g;
    }

    // ── Multi-target greedy scoring ──────────────────────────
    private void SelectTarget()
    {
        double best = double.NegativeInfinity;
        int    id   = -1;

        foreach (var kv in _enemies)
        {
            if (!kv.Value.Alive) continue;
            EnemyInfo en = kv.Value;
            double dist  = DistanceTo(en.X, en.Y);
            double score = W_DIST / (dist + 1.0) + W_HP / (en.Energy + 1.0);

            double maxDmg = 4 * MAX_FP + 2 * (MAX_FP - 1);
            if (en.Energy <= maxDmg) score += W_KILL;

            if (score > best) { best = score; id = kv.Key; }
        }
        _targetId = id;
    }

    // ── Events ───────────────────────────────────────────────
    public override void OnHitByBullet(HitByBulletEvent e)
    {
        double esc  = SAG_BASE + e.Bullet.Power * SAG_FP_SCALE;
        double side = _rng.Next(2) == 0 ? 90.0 : -90.0;
        // [FIX-5] Normalize perp sebelum SetTurnRight
        double perp = NormalizeRelativeAngle(CalcBearing(e.Bullet.Direction) + side);
        SetTurnRight(perp);
        SetForward(_survival ? esc * 0.5 : esc);
        _sagLock = SAG_LOCK_TURNS;
    }

    public override void OnHitWall(HitWallEvent e)
    {
        SetBack(50);
        SetTurnRight(90);
        _sagLock = SAG_LOCK_TURNS / 2;
    }

    public override void OnHitBot(HitBotEvent e)
    {
        if (_enemies.TryGetValue(e.VictimId, out EnemyInfo en) && en.Energy < RAM_ENERGY_THRESH)
            SetForward(40);
        else
        {
            SetBack(70);
            _sagLock = SAG_LOCK_TURNS;
        }
    }

    public override void OnBotDeath(BotDeathEvent e)
    {
        if (_enemies.TryGetValue(e.VictimId, out EnemyInfo en)) en.Alive = false;
        if (e.VictimId == _targetId) _targetId = -1;
    }

    public override void OnBulletHit(BulletHitBotEvent e)    => _bulletsHit++;
    public override void OnBulletFired(BulletFiredEvent e)    => _bulletsFired++;
    public override void OnBulletHitWall(BulletHitWallEvent e)=> _bulletsHitWall++;
    public override void OnBulletHitBullet(BulletHitBulletEvent e) { }

    // ── Bullet simulation ────────────────────────────────────
    private void AdvanceBullets()
    {
        for (int i = _bullets.Count - 1; i >= 0; i--)
        {
            DangerBullet b   = _bullets[i];
            double       rad = b.Dir * Math.PI / 180.0;
            b.X += b.Spd * Math.Cos(rad);
            b.Y += b.Spd * Math.Sin(rad);
            _bullets[i] = b;

            if (b.X < -80 || b.X > ArenaWidth  + 80 ||
                b.Y < -80 || b.Y > ArenaHeight + 80)
                _bullets.RemoveAt(i);
        }
    }

    // ── Math helpers ─────────────────────────────────────────
    static double D2(double x1, double y1, double x2, double y2)
        => (x1-x2)*(x1-x2) + (y1-y2)*(y1-y2);

    static double ReflectClamp(double v, double lo, double hi)
    {
        if (v < lo) return lo + (lo - v);
        if (v > hi) return hi - (v - hi);
        return v;
    }

    static double LinePointDist(double px, double py,
                                 double x1, double y1,
                                 double x2, double y2)
    {
        double dx = x2-x1, dy = y2-y1;
        double len2 = dx*dx + dy*dy;
        if (len2 < 1e-9) return Math.Sqrt(D2(px,py,x1,y1));
        return Math.Abs(dy*px - dx*py + x2*y1 - y2*x1) / Math.Sqrt(len2);
    }
}

// ── Enemy info ───────────────────────────────────────────────
public class EnemyInfo
{
    public double X, Y, Speed, DirRad, AvRad;
    // [FIX-7] Energy default 100 bukan 0, mencegah false drop di scan pertama
    public double Energy  = 100.0;
    public bool   Alive   = true;
    double _prevDir       = double.NaN;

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

// ── Danger bullet ─────────────────────────────────────────────
public struct DangerBullet
{
    public double X, Y, Spd, Dir, Pwr;
}