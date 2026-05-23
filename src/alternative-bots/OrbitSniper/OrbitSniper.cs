using System;
using System.Linq;
using System.Drawing;
using System.Collections.Generic;
using Robocode.TankRoyale.BotApi;
using Robocode.TankRoyale.BotApi.Events;

// ============================================================
// OrbitSniper — Alt-1  (v2, all bugs fixed)
// ------------------------------------------------------------
// HEURISTIC (GREEDY):
//   Setiap tick evaluasi 3 radius orbit kandidat (dekat/sedang/jauh).
//   Pilih radius yang memberi skor tertinggi berdasarkan:
//     score = expected_damage × hit_probability
//           + energy_return × 0.5
//           + survival_bonus
//           - fp_cost_penalty
//           - wall_risk_penalty
//
// FIX v2:
//   [BUG 1 KRITIS] ScoreRadius: cx/cy kini dihitung dari posisi KITA
//                  (bukan posisi musuh) — wall-check jadi akurat
//   [BUG 2]        orbitOffset variable mati — dihapus, diganti logika benar
//   [BUG 3]        LinearPredict → AvPredict: angular velocity diupdate tiap iter
//   [BUG 4]        SetForward(Inf) → SetForward(ORBIT_STEP) per tick
//   [BUG 5]        correctionAngle tidak lagi dikali _orbitDir
//   [BUG 6]        EnemySnapshot kini menyimpan AvRad dengan EMA smoothing
// ============================================================

public class OrbitSniper : Bot
{
    // ── Tuning ──────────────────────────────────────────────
    // Orbit radius candidates
    const double RADIUS_NEAR    = 180.0;
    const double RADIUS_MID     = 280.0;
    const double RADIUS_FAR     = 420.0;

    // Orbit movement
    const double ORBIT_STEP     = 160.0;  // [FIX BUG 4] jarak konkret per tick
    const double ORBIT_TURN     = 8.0;    // max body turn saat orbit

    // Distance correction (koreksi jika terlalu dekat/jauh dari radius)
    const double DIST_CORRECT   = 0.18;   // seberapa agresif koreksi jarak

    // Fire control
    const double FP_NEAR        = 3.0;
    const double FP_MID         = 2.0;
    const double FP_FAR         = 1.0;
    const double GUN_ALIGN_DEG  = 5.0;
    const double ENERGY_MIN     = 12.0;   // survival threshold

    // Wall safety
    const double WALL_MARGIN    = 40.0;
    const double WALL_PENALTY   = 999.0;

    // Radar
    const double RADAR_SWING    = 2.2;

    // Angular velocity EMA  [FIX BUG 6]
    const double AV_EMA         = 0.35;

    // Target selection weights
    const double W_DIST         = 1.0;
    const double W_HP           = 0.6;

    // ── State ────────────────────────────────────────────────
    readonly Random _rng = new Random();
    readonly Dictionary<int, EnemySnapshot> _enemies = new Dictionary<int, EnemySnapshot>();

    int    _targetId    = -1;
    int    _orbitDir    = 1;       // +1 CW, -1 CCW
    double _orbitRadius = RADIUS_MID;
    bool   _survival    = false;

    // ── Boot ────────────────────────────────────────────────
    static void Main(string[] args) => new OrbitSniper().Start();
    OrbitSniper() : base(BotInfo.FromFile("OrbitSniper.json")) { }

    // ── Round init ───────────────────────────────────────────
    public override void Run()
    {
        BodyColor   = Color.FromArgb(0x1A, 0x03, 0x36);
        TurretColor = Color.FromArgb(0x3D, 0x0B, 0x6E);
        RadarColor  = Color.FromArgb(0xBF, 0x5F, 0xFF);
        BulletColor = Color.FromArgb(0xFF, 0xFF, 0x00);
        ScanColor   = Color.FromArgb(0xBF, 0x5F, 0xFF);
        TracksColor = Color.FromArgb(0x0D, 0x00, 0x1A);
        GunColor    = Color.FromArgb(0x7B, 0x2F, 0xBF);

        AdjustGunForBodyTurn   = true;
        AdjustRadarForGunTurn  = true;
        AdjustRadarForBodyTurn = true;

        _enemies.Clear();
        _targetId    = -1;
        _orbitDir    = _rng.Next(2) == 0 ? 1 : -1;
        _orbitRadius = RADIUS_MID;
        _survival    = false;

        SetTurnRadarRight(double.PositiveInfinity);
    }

    // ── Tick ────────────────────────────────────────────────
    public override void OnTick(TickEvent e)
    {
        _survival = Energy < ENERGY_MIN;
        SelectTarget();

        if (_targetId >= 0 && _enemies.TryGetValue(_targetId, out EnemySnapshot snap))
        {
            // GREEDY: pilih radius orbit terbaik tiap tick
            _orbitRadius = ChooseBestRadius(snap);
            DoOrbit(snap);
        }
        else
        {
            SetTurnRadarRight(double.PositiveInfinity);
            SetForward(60);
        }
    }

    // ── GREEDY CORE: evaluasi 3 radius kandidat ──────────────
    private double ChooseBestRadius(EnemySnapshot snap)
    {
        double[] candidates = { RADIUS_NEAR, RADIUS_MID, RADIUS_FAR };
        double   bestScore  = double.NegativeInfinity;
        double   bestRadius = _orbitRadius;

        foreach (double r in candidates)
        {
            double score = ScoreRadius(r, snap);
            if (score > bestScore) { bestScore = score; bestRadius = r; }
        }
        return bestRadius;
    }

    // ── Scoring: greedy objective per radius ─────────────────
    private double ScoreRadius(double r, EnemySnapshot snap)
    {
        // [FIX BUG 1 & 2] Hitung titik orbit kita pada radius r mengelilingi musuh.
        // Titik orbit = posisi di mana KITA akan berada setelah orbit stabil.
        // Kita proyeksikan: dari posisi musuh, mundur sejauh r ke arah berlawanan dari kita.
        double angleFromEnemyToUs = Math.Atan2(Y - snap.Y, X - snap.X);
        // Titik orbit = di sekeliling musuh, pada arah dari musuh ke kita, jarak r
        double cx = snap.X + r * Math.Cos(angleFromEnemyToUs);
        double cy = snap.Y + r * Math.Sin(angleFromEnemyToUs);

        // Wall risk: jika titik orbit keluar margin dinding → skip
        if (cx < WALL_MARGIN || cx > ArenaWidth  - WALL_MARGIN ||
            cy < WALL_MARGIN || cy > ArenaHeight - WALL_MARGIN)
            return -WALL_PENALTY;

        // Expected damage dan hit probability
        double fp      = FirepowerForRadius(r);
        double dmg     = 4 * fp + (fp > 1.0 ? 2 * (fp - 1.0) : 0);
        double hitProb = EstimateHitProbability(r, fp);
        double expDmg  = dmg * hitProb;

        // Energy return jika peluru kena (3x fp)
        double energyReturn = 3.0 * fp * hitProb;

        // Survival: bonus radius jauh agar lebih aman
        double survivalBonus = _survival ? (r / RADIUS_FAR) * 2.5 : 0;

        // Kill bonus: jika damage cukup untuk bunuh target sekarang
        double killBonus = (snap.Energy > 0 && snap.Energy <= dmg) ? 3.0 : 0;

        // Net score
        double score = expDmg
                     + energyReturn * 0.5
                     + survivalBonus
                     + killBonus
                     - fp * 0.3;       // biaya energi tembak

        return score;
    }

    // ── Hit probability estimator ────────────────────────────
    private double EstimateHitProbability(double radius, double fp)
    {
        double bulletSpeed  = CalcBulletSpeed(fp);
        double travelTime   = radius / bulletSpeed;
        // Musuh max 8 unit/tick, bot width ~36px
        double maxEvadeDist = travelTime * 8.0;
        double hitWindow    = 36.0;
        return Math.Min(1.0, hitWindow / (maxEvadeDist + hitWindow));
    }

    // ── Firepower dari radius ─────────────────────────────────
    private double FirepowerForRadius(double r)
    {
        if (_survival)        return 1.0;
        if (r <= RADIUS_NEAR) return FP_NEAR;
        if (r <= RADIUS_MID)  return FP_MID;
        return FP_FAR;
    }

    // ── Eksekusi orbit + radar lock + aim + fire ─────────────
    private void DoOrbit(EnemySnapshot snap)
    {
        double dist = DistanceTo(snap.X, snap.Y);

        // ── MOVEMENT ─────────────────────────────────────────
        // Bearing ke target
        double bearingToTarget = NormalizeRelativeAngle(BearingTo(snap.X, snap.Y));

        // Arah orbit: 90° ke kanan atau kiri dari musuh
        double orbitBearing = bearingToTarget + 90.0 * _orbitDir;

        // [FIX BUG 5] Koreksi jarak: tanpa dikali _orbitDir
        // Jika terlalu dekat → tambah komponen menjauh, jika terlalu jauh → mendekat
        double distError       = dist - _orbitRadius;
        double correctionAngle = Math.Atan2(distError * DIST_CORRECT, _orbitRadius)
                                 * 180.0 / Math.PI;
        // Koreksi mengarahkan kita ke/dari musuh — tetap di sisi orbit
        orbitBearing = NormalizeRelativeAngle(orbitBearing + correctionAngle);

        SetTurnRight(orbitBearing);

        // [FIX BUG 4] Jarak konkret per tick, bukan Infinity
        // Jika harus belok banyak → gerak pendek agar tidak overshoot
        double moveDist = ORBIT_STEP * Math.Cos(orbitBearing * Math.PI / 180.0);
        SetForward(Math.Abs(moveDist) < 20 ? ORBIT_STEP : moveDist);

        // ── RADAR LOCK ───────────────────────────────────────
        double radarBearing = RadarBearingTo(snap.X, snap.Y);
        SetTurnRadarLeft(radarBearing * RADAR_SWING);

        // ── TARGETING: AvPredict (FIX BUG 3 & 6) ────────────
        double fp          = FirepowerForRadius(_orbitRadius);
        double bulletSpeed = CalcBulletSpeed(fp);

        double px, py;
        AvPredict(snap, bulletSpeed, out px, out py);

        // Clamp ke arena
        px = Math.Max(WALL_MARGIN, Math.Min(ArenaWidth  - WALL_MARGIN, px));
        py = Math.Max(WALL_MARGIN, Math.Min(ArenaHeight - WALL_MARGIN, py));

        SetTurnGunLeft(GunBearingTo(px, py));

        // ── FIRE ─────────────────────────────────────────────
        bool aligned = Math.Abs(GunTurnRemaining) <= GUN_ALIGN_DEG;
        if (GunHeat == 0 && aligned && Energy > fp + 0.1)
            SetFire(fp);
    }

    // ── [FIX BUG 3] Angular velocity predictor ───────────────
    // Upgrade dari LinearPredict — kini arah musuh diupdate tiap iterasi
    private void AvPredict(EnemySnapshot snap, double bulletSpeed,
                            out double px, out double py)
    {
        px = snap.X;
        py = snap.Y;
        double dir = snap.DirRad;
        double spd = snap.Speed;
        double av  = snap.AvRad; // [FIX BUG 6] kini ada di EnemySnapshot

        for (int t = 1; t < 90; t++)
        {
            double d = Math.Sqrt((px - X) * (px - X) + (py - Y) * (py - Y));
            if (t * bulletSpeed >= d) break;

            // [FIX BUG 3] Update direction setiap iterasi
            dir += av;
            px  += spd * Math.Cos(dir);
            py  += spd * Math.Sin(dir);
        }
    }

    // ── Target selection ─────────────────────────────────────
    private void SelectTarget()
    {
        double best = double.NegativeInfinity;
        int    id   = -1;

        foreach (var kv in _enemies)
        {
            if (!kv.Value.Alive) continue;
            double dist  = DistanceTo(kv.Value.X, kv.Value.Y);
            double score = W_DIST / (dist + 1.0) + W_HP / (kv.Value.Energy + 1.0);
            if (kv.Key == _targetId) score += 0.3; // kontinuitas target
            if (score > best) { best = score; id = kv.Key; }
        }
        _targetId = id;
    }

    // ── Events ───────────────────────────────────────────────
    public override void OnScannedBot(ScannedBotEvent e)
    {
        if (!_enemies.TryGetValue(e.ScannedBotId, out EnemySnapshot snap))
        {
            snap = new EnemySnapshot();
            _enemies[e.ScannedBotId] = snap;
        }
        snap.Update(e, AV_EMA); // [FIX BUG 6] pass AV_EMA untuk smoothing
    }

    public override void OnHitByBullet(HitByBulletEvent e)
    {
        // Balik arah orbit — musuh tidak bisa prediksi gerakan berikutnya
        _orbitDir = -_orbitDir;
        SetForward(35 + e.Bullet.Power * 18);
    }

    public override void OnHitWall(HitWallEvent e)
    {
        _orbitDir    = -_orbitDir;
        _orbitRadius = Math.Min(_orbitRadius + 50, RADIUS_FAR);
        SetBack(40);
        SetTurnRight(90);
    }

    public override void OnHitBot(HitBotEvent e)
    {
        if (_enemies.TryGetValue(e.VictimId, out EnemySnapshot en) && en.Energy < 10)
            SetForward(40); // terus ram jika musuh hampir mati
        else
        {
            _orbitDir = -_orbitDir;
            SetBack(55);
        }
    }

    public override void OnBotDeath(BotDeathEvent e)
    {
        if (_enemies.TryGetValue(e.VictimId, out EnemySnapshot en)) en.Alive = false;
        if (e.VictimId == _targetId) _targetId = -1;
    }
}

// ── Enemy snapshot (v2: dengan AvRad) ────────────────────────
public class EnemySnapshot
{
    public double X, Y, Energy, Speed, DirRad;
    public double AvRad  = 0;   // [FIX BUG 6] angular velocity (rad/turn), EMA smoothed
    public bool   Alive  = true;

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
            // Delta heading, normalized ke [-π, π]
            double delta = newDir - _prevDir;
            while (delta >  Math.PI) delta -= 2 * Math.PI;
            while (delta < -Math.PI) delta += 2 * Math.PI;

            // EMA smoothing: kurangi noise dari gap scan
            AvRad = alpha * delta + (1.0 - alpha) * AvRad;
        }
        _prevDir = newDir;
        DirRad   = newDir;
    }
}