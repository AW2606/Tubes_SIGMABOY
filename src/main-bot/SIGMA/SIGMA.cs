using System;
using System.Linq;
using System.Drawing;
using System.Collections.Generic;
using Robocode.TankRoyale.BotApi;
using Robocode.TankRoyale.BotApi.Events;

// ============================================================
// SIGMA — Alt-2
// ------------------------------------------------------------
// HEURISTIC (GREEDY):
//   Pilih firepower yang memaksimalkan "net energy drain" ke musuh
//   per turn: bukan damage terbesar, tapi yang paling efisien
//   menguras energi musuh SAMBIL menjaga energi kita tetap aman.
//
//   net_drain = (damage_to_enemy) - (energy_we_spend)
//             + (3 * fp jika kena) - (risk_of_being_hit)
//
//   Filosofi: paksa musuh kehabisan energi → mereka tidak bisa
//   tembak → kita bebas menyerang tanpa risiko.
//
// MOVEMENT  : Figure-8 / weaving untuk hindari peluru
// TARGETING : Angular velocity prediction (EMA smoothed)
// FIRE CTL  : Greedy net-drain optimization
// EVASION   : Weave amplitude adaptif dari estimasi bahaya
// ============================================================

public class SIGMA : Bot
{
    // ── Tuning ──────────────────────────────────────────────
    // Fire control
    const double MIN_FP            = 0.1;
    const double MAX_FP            = 3.0;
    const double GUN_ALIGN_DEG     = 5.0;
    const double ENERGY_BUFFER     = 25.0;  // jaga energi di atas ini
    const double DRAIN_WEIGHT      = 1.5;   // bobot damage ke musuh
    const double COST_WEIGHT       = 1.0;   // bobot energi yang kita keluarkan
    const double RETURN_WEIGHT     = 0.8;   // bobot energi yang kita dapat kembali

    // Weave movement
    const double WEAVE_BASE        = 120.0; // jarak dasar weave
    const double WEAVE_AMPLITUDE   = 60.0;  // variasi jarak
    const double APPROACH_DIST     = 250.0; // mulai approach jika lebih jauh dari ini
    const double SAFE_DIST         = 180.0; // jarak aman minimum

    // Radar
    const double RADAR_SWING       = 2.0;

    // Angular velocity EMA
    const double AV_EMA            = 0.3;

    // Target selection weights
    const double W_DIST            = 0.8;
    const double W_HP              = 1.2;   // lebih prioritas target lemah
    const double W_DRAIN_POTENTIAL = 1.5;   // prioritas target yang bisa kita drain

    // ── State ────────────────────────────────────────────────
    readonly Random _rng = new Random();
    readonly Dictionary<int, VampireTarget> _targets = new Dictionary<int, VampireTarget>();

    int    _targetId     = -1;
    int    _weaveDir     = 1;
    int    _weaveTick    = 0;
    double _weavePeriod  = 20; // turns per half-weave
    bool   _survival     = false;

    // ── Boot ────────────────────────────────────────────────
    static void Main(string[] args) => new SIGMA().Start();
    SIGMA() : base(BotInfo.FromFile("SIGMA.json")) { }

    // ── Round init ───────────────────────────────────────────
    public override void Run()
    {
        BodyColor   = Color.FromArgb(0x1A, 0x00, 0x00);
        TurretColor = Color.FromArgb(0x5C, 0x00, 0x00);
        RadarColor  = Color.FromArgb(0xFF, 0x11, 0x11);
        BulletColor = Color.FromArgb(0xFF, 0x66, 0x00);
        ScanColor   = Color.FromArgb(0xFF, 0x11, 0x11);
        TracksColor = Color.FromArgb(0x0D, 0x00, 0x00);
        GunColor    = Color.FromArgb(0x8B, 0x00, 0x00);

        AdjustGunForBodyTurn   = true;
        AdjustRadarForGunTurn  = true;
        AdjustRadarForBodyTurn = true;

        _targets.Clear();
        _targetId   = -1;
        _weaveDir   = _rng.Next(2) == 0 ? 1 : -1;
        _weaveTick  = 0;
        _survival   = false;

        SetTurnRadarRight(double.PositiveInfinity);
    }

    // ── Tick ────────────────────────────────────────────────
    public override void OnTick(TickEvent e)
    {
        _survival = Energy < ENERGY_BUFFER * 0.5;
        _weaveTick++;

        SelectTarget();

        if (_targetId >= 0 && _targets.TryGetValue(_targetId, out VampireTarget tgt))
        {
            DoWeaveApproach(tgt);
            DoAimAndFire(tgt);
            DoRadarLock(tgt);
        }
        else
        {
            SetTurnRadarRight(double.PositiveInfinity);
            SetForward(80);
        }
    }

    // ── GREEDY CORE: pilih firepower optimal ─────────────────
    // Objective: net energy drain ke musuh per unit energi kita
    private double ChooseFirepower(VampireTarget tgt, double dist)
    {
        double bestScore = double.NegativeInfinity;
        double bestFp    = 1.0;

        // Evaluasi semua firepower dari 0.1 sampai 3.0 (step 0.1)
        for (double fp = MIN_FP; fp <= MAX_FP + 0.05; fp += 0.1)
        {
            fp = Math.Round(fp, 1);
            double score = ScoreFirepower(fp, tgt, dist);
            if (score > bestScore)
            {
                bestScore = score;
                bestFp    = fp;
            }
        }
        return bestFp;
    }

    private double ScoreFirepower(double fp, VampireTarget tgt, double dist)
    {
        // 1. Damage yang akan kita berikan ke musuh
        double damage = 4 * fp + (fp > 1.0 ? 2 * (fp - 1.0) : 0);

        // 2. Estimasi hit probability berdasarkan jarak
        double bulletSpeed = CalcBulletSpeed(fp);
        double travelTime  = dist / bulletSpeed;
        double evadeChance = Math.Min(0.9, travelTime * 0.04); // lebih lama = lebih susah kena
        double hitProb     = 1.0 - evadeChance;

        // 3. Net drain: damage ke musuh * hitProb - energi kita
        double netDrain = DRAIN_WEIGHT  * damage  * hitProb
                        - COST_WEIGHT   * fp
                        + RETURN_WEIGHT * (3 * fp) * hitProb; // energi balik jika kena

        // 4. Kill bonus: jika damage cukup untuk bunuh, beri bonus besar
        if (damage >= tgt.Energy && tgt.Energy > 0)
            netDrain += 5.0; // kill bonus di scoring

        // 5. Energy guard: jangan keluarkan lebih dari yang aman
        if (Energy - fp < ENERGY_BUFFER && !_survival)
            netDrain -= 10.0; // penalti besar jika terlalu boros

        // 6. Survival mode: hanya tembak ringan
        if (_survival && fp > 1.0)
            netDrain -= 20.0;

        return netDrain;
    }

    // ── Weave approach movement ──────────────────────────────
    // Figure-8 yang membawa kita mendekat sambil menghindar
    private void DoWeaveApproach(VampireTarget tgt)
    {
        double dist        = DistanceTo(tgt.X, tgt.Y);
        double bearingToTgt = NormalizeRelativeAngle(BearingTo(tgt.X, tgt.Y));

        // Hitung periode weave dari danger level (makin bahaya = weave lebih cepat)
        _weavePeriod = Math.Max(10, 25 - tgt.ThreatLevel * 3);

        // Weave: bolak-balik arah setiap weavePeriod turn
        if (_weaveTick % (int)_weavePeriod == 0)
            _weaveDir = -_weaveDir;

        // Komponen 1: menuju target (atau menjauhi jika sudah terlalu dekat)
        double approachAngle;
        if (dist > APPROACH_DIST)
            approachAngle = bearingToTgt;         // dekati target
        else if (dist < SAFE_DIST)
            approachAngle = bearingToTgt + 180;   // mundur jika terlalu dekat
        else
            approachAngle = bearingToTgt + 90 * _weaveDir; // orbit jika di zona aman

        // Komponen 2: weave offset (lateral oscillation)
        double weaveOffset = _weaveDir * WEAVE_AMPLITUDE
                           * Math.Sin(_weaveTick * Math.PI / _weavePeriod);

        double finalBearing = NormalizeRelativeAngle(approachAngle + weaveOffset);

        // Jarak gerak: lebih jauh jika bahaya, lebih dekat jika aman
        double moveDist = WEAVE_BASE + tgt.ThreatLevel * 20;

        SetTurnRight(finalBearing);
        SetForward(finalBearing > 90 || finalBearing < -90 ? -moveDist : moveDist);
    }

    // ── Aim and fire ─────────────────────────────────────────
    private void DoAimAndFire(VampireTarget tgt)
    {
        double dist = DistanceTo(tgt.X, tgt.Y);

        // Greedy firepower selection
        double fp          = ChooseFirepower(tgt, dist);
        double bulletSpeed = CalcBulletSpeed(fp);

        // Angular velocity prediction
        double px, py;
        AvPredict(tgt, bulletSpeed, out px, out py);

        px = Math.Max(20, Math.Min(ArenaWidth  - 20, px));
        py = Math.Max(20, Math.Min(ArenaHeight - 20, py));

        SetTurnGunLeft(GunBearingTo(px, py));

        bool aligned = Math.Abs(GunTurnRemaining) <= GUN_ALIGN_DEG;
        if (GunHeat == 0 && aligned && Energy > fp + 0.1)
            SetFire(fp);
    }

    // ── Angular velocity predictor ───────────────────────────
    private void AvPredict(VampireTarget tgt, double bulletSpeed,
                            out double px, out double py)
    {
        px = tgt.X; py = tgt.Y;
        double dir = tgt.DirRad;
        double spd = tgt.Speed;
        double av  = tgt.AvRad;

        for (int t = 1; t < 80; t++)
        {
            double d = Math.Sqrt((px-X)*(px-X)+(py-Y)*(py-Y));
            if (t * bulletSpeed >= d) break;
            dir += av;
            px  += spd * Math.Cos(dir);
            py  += spd * Math.Sin(dir);
        }
    }

    // ── Radar lock ───────────────────────────────────────────
    private void DoRadarLock(VampireTarget tgt)
    {
        double rb = RadarBearingTo(tgt.X, tgt.Y);
        SetTurnRadarLeft(rb * RADAR_SWING);
    }

    // ── Target selection ─────────────────────────────────────
    // Greedy: prioritas target yang paling mudah di-drain
    private void SelectTarget()
    {
        double best = double.NegativeInfinity;
        int    id   = -1;

        foreach (var kv in _targets)
        {
            if (!kv.Value.Alive) continue;
            VampireTarget t = kv.Value;
            double dist     = DistanceTo(t.X, t.Y);

            // Drain potential: berapa cepat kita bisa menguras energinya
            // Musuh dengan energi rendah = lebih dekat ke kondisi tidak bisa tembak
            double drainPotential = 100.0 / (t.Energy + 1.0);

            double score = W_DIST            / (dist + 1.0)
                         + W_HP              / (t.Energy + 1.0)
                         + W_DRAIN_POTENTIAL * drainPotential;

            // Bonus: target yang sudah kita lock (kontinuitas)
            if (kv.Key == _targetId) score += 0.5;

            if (score > best) { best = score; id = kv.Key; }
        }
        _targetId = id;
    }

    // ── Events ───────────────────────────────────────────────
    public override void OnScannedBot(ScannedBotEvent e)
    {
        if (!_targets.TryGetValue(e.ScannedBotId, out VampireTarget tgt))
        {
            tgt = new VampireTarget();
            _targets[e.ScannedBotId] = tgt;
        }

        // Deteksi musuh tembak (energy drop)
        double drop = tgt.Energy - e.Energy;
        if (drop > 0.09 && drop <= MAX_FP)
            tgt.ThreatLevel = Math.Min(tgt.ThreatLevel + 1, 5);
        else if (drop <= 0)
            tgt.ThreatLevel = Math.Max(tgt.ThreatLevel - 0.2, 0); // decay

        tgt.Update(e, AV_EMA);
    }

    public override void OnHitByBullet(HitByBulletEvent e)
    {
        // Weave direction flip — musuh tidak bisa predict gerakan berikutnya
        _weaveDir  = -_weaveDir;
        _weaveTick = 0; // reset periode
        double esc = 60 + e.Bullet.Power * 20;
        double perp = NormalizeRelativeAngle(CalcBearing(e.Bullet.Direction))
                    + (_rng.Next(2) == 0 ? 90 : -90);
        SetTurnRight(perp);
        SetForward(esc);
    }

    public override void OnHitWall(HitWallEvent e)
    {
        SetBack(50);
        SetTurnRight(90 + _rng.NextDouble() * 45);
    }

    public override void OnHitBot(HitBotEvent e)
    {
        if (_targets.TryGetValue(e.VictimId, out VampireTarget t) && t.Energy < 8)
            SetForward(40); // ram jika hampir mati
        else
            SetBack(60);
    }

    public override void OnBotDeath(BotDeathEvent e)
    {
        if (_targets.TryGetValue(e.VictimId, out VampireTarget t)) t.Alive = false;
        if (e.VictimId == _targetId) _targetId = -1;
    }
}

// ── Vampire target data ──────────────────────────────────────
public class VampireTarget
{
    public double X, Y, Energy, Speed, DirRad, AvRad;
    public double ThreatLevel = 0; // 0-5, naik setiap musuh tembak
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