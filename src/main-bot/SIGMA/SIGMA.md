using System;
using System.Linq;
using System.Drawing;
using System.Collections.Generic;
using Robocode.TankRoyale.BotApi;
using Robocode.TankRoyale.BotApi.Events;

// ============================================================
// GreedyHunter v2
// ------------------------------------------------------------
// TARGETING  : Angular velocity extrapolation + wall bounce
// MOVEMENT   : Adaptive anti-gravity, non-conflicting with SAG
// EVASION    : Variable-distance SAG — owns its own move lock
// FIRE CTL   : Kill-shot logic, conservative energy budget
// RADAR      : Overswing lock, priority sweep
// EXTRA      : Survival mode, Ram opportunist, Multi-target score
// ============================================================

public class GreedyHunter : Bot
{
    // ── Tuning ──────────────────────────────────────────────
    // Fire
    const double MIN_FP              = 0.1;
    const double MAX_FP              = 3.0;
    const double GUN_ALIGN_DEG       = 5.0;    // max error before we hold fire
    const double ENERGY_SAFE         = 30.0;   // try to stay above this
    const double ENERGY_CRITICAL     = 15.0;   // survival mode threshold
    const double FP_DIST_FACTOR      = 6.0;    // base = Energy / dist * factor
    const double FP_DIST_NEAR        = 150.0;  // below → prefer heavier shots
    const double FP_DIST_FAR         = 400.0;  // above → prefer lighter (faster) shots

    // Ram
    const double RAM_ENERGY_THRESH   = 8.0;    // ram if enemy below this
    const double RAM_DIST_THRESH     = 90.0;   // and we're within this

    // SAG evasion
    const double SAG_BASE            = 80.0;   // minimum strafe distance
    const double SAG_FP_SCALE        = 25.0;   // extra distance per bullet power
    const int    SAG_LOCK_TURNS      = 6;      // turns we "own" movement after evasion trigger

    // Anti-gravity movement
    const double WALL_MARGIN         = 35.0;
    const double GRAV_ENEMY          = 500.0;
    const double GRAV_BULLET         = 200.0;
    const double GRAV_CORNER         = 150.0;
    const double GRAV_JITTER         = 10.0;
    const double MIN_RADIUS          = 140.0;
    const double MAX_RADIUS          = 340.0;
    const int    GRAV_POINTS         = 48;
    const double DEST_IMPROVE_RATIO  = 0.88;   // only update dest if this much better

    // Radar
    const double RADAR_OVERSWING     = 2.5;    // multiplier for lock overswing

    // Targeting
    const double AV_EMA              = 0.35;   // angular velocity smoothing (lower = smoother)
    const int    PREDICT_MAX_ITER    = 90;

    // Multi-target scoring weights
    const double W_DIST              = 1.2;
    const double W_HP                = 0.5;
    const double W_KILL              = 3.0;    // can kill this turn bonus

    // ── State ────────────────────────────────────────────────
    readonly Random _rng = new Random();
    readonly Dictionary<int, EnemyInfo> _enemies = new Dictionary<int, EnemyInfo>();
    readonly List<DangerBullet> _bullets          = new List<DangerBullet>();

    int    _targetId      = -1;
    double _destX, _destY;

    // SAG movement lock — when > 0, UpdateMovement is suspended
    int    _sagLock       = 0;
    bool   _survival      = false;

    // ── Boot ────────────────────────────────────────────────
    static void Main(string[] args) => new GreedyHunter().Start();
    GreedyHunter() : base(BotInfo.FromFile("GreedyHunter.json")) { }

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

        // Decouple body / gun / radar so they rotate independently
        AdjustGunForBodyTurn   = true;
        AdjustRadarForGunTurn  = true;
        AdjustRadarForBodyTurn = true;

        _enemies.Clear();
        _bullets.Clear();
        _targetId = -1;
        _sagLock  = 0;
        _survival = false;
        _destX    = X;
        _destY    = Y;

        SetTurnRadarRight(double.PositiveInfinity); // start sweeping
    }

    // ── Tick ────────────────────────────────────────────────
    public override void OnTick(TickEvent e)
    {
        // 1. Advance simulated danger bullets
        AdvanceBullets();

        // 2. Survival mode flag
        _survival = Energy < ENERGY_CRITICAL;

        // 3. Greedy target selection
        SelectTarget();

        // 4. Movement — anti-gravity, but ONLY if SAG lock expired
        if (_sagLock > 0)
            _sagLock--;
        else
            UpdateAntiGravity();

        // 5. Radar fallback sweep if no target
        if (_targetId < 0)
            SetTurnRadarRight(double.PositiveInfinity);
    }

    // ── Scanned bot ─────────────────────────────────────────
    public override void OnScannedBot(ScannedBotEvent e)
    {
        // Update or create enemy record
        if (!_enemies.TryGetValue(e.ScannedBotId, out EnemyInfo info))
        {
            info = new EnemyInfo();
            _enemies[e.ScannedBotId] = info;
        }

        double prevEnergy = info.Energy;
        info.Update(e, AV_EMA);

        // ── Detect enemy shot via energy drop ───────────────
        double drop = prevEnergy - e.Energy;
        if (drop > 0.09 && drop <= MAX_FP)
        {
            // Register simulated danger bullet (coming from enemy toward arena center)
            double dirToUs = (DirectionTo(e.X, e.Y) + 180.0 + 360.0) % 360.0;
            _bullets.Add(new DangerBullet
            {
                X    = e.X, Y = e.Y,
                Spd  = CalcBulletSpeed(drop),
                Dir  = dirToUs,
                Pwr  = drop
            });

            // ── SAG evasion: perpendicular to incoming threat ──
            // Only trigger if we own the movement lock (not already evading)
            if (_sagLock == 0)
            {
                // Perpendicular bearing relative to body — pick random side
                double perpAngle = NormalizeRelativeAngle(BearingTo(e.X, e.Y))
                                   + (_rng.Next(2) == 0 ? 90 : -90);
                double strafeDist = SAG_BASE + drop * SAG_FP_SCALE;

                // In survival mode, strafe shorter to conserve turning time
                if (_survival) strafeDist *= 0.6;

                SetTurnRight(perpAngle);
                SetForward(strafeDist);
                _sagLock = SAG_LOCK_TURNS; // suspend anti-grav for N turns
            }
        }

        // ── Radar lock on target ─────────────────────────────
        if (e.ScannedBotId == _targetId || _targetId < 0)
        {
            _targetId = e.ScannedBotId;
            double rb = RadarBearingTo(e.X, e.Y);
            // Overswing: rotate past target so next sweep catches it again
            SetTurnRadarLeft(rb * RADAR_OVERSWING);
        }

        // Only fire at current target
        if (e.ScannedBotId != _targetId) return;

        AimAndFire(e, info);
    }

    // ── Aim & fire ──────────────────────────────────────────
    private void AimAndFire(ScannedBotEvent e, EnemyInfo info)
    {
        double dist = DistanceTo(e.X, e.Y);

        // Ram opportunist: enemy nearly dead + we're close → body-slam
        if (e.Energy <= RAM_ENERGY_THRESH && dist <= RAM_DIST_THRESH && !_survival)
        {
            double ramTurn = NormalizeRelativeAngle(BearingTo(e.X, e.Y));
            SetTurnRight(ramTurn);
            SetForward(dist + 30);
            _sagLock = SAG_LOCK_TURNS; // own the movement during ram
            return;
        }

        // Compute firepower (conservative energy budget)
        double fp = CalcFirepower(e, dist);

        // Predict enemy position
        double px, py;
        PredictPosition(e, info, CalcBulletSpeed(fp), out px, out py);

        // Wall-bounce clamp on prediction
        px = ReflectClamp(px, WALL_MARGIN, ArenaWidth  - WALL_MARGIN);
        py = ReflectClamp(py, WALL_MARGIN, ArenaHeight - WALL_MARGIN);

        // Aim gun
        double gb = GunBearingTo(px, py);
        SetTurnGunLeft(gb);

        // Fire only if aligned and gun cool; survival: max fp = 1
        bool aligned = Math.Abs(GunTurnRemaining) <= GUN_ALIGN_DEG;
        if (GunHeat == 0 && aligned)
        {
            if (_survival) fp = Math.Min(fp, 1.0);
            SetFire(fp);
        }
    }

    // ── Firepower: kill-shot greedy + energy budget ─────────
    private double CalcFirepower(ScannedBotEvent e, double dist)
    {
        double fp;

        // Distance tiers: near=heavy shot, far=light shot (faster bullet)
        if (dist < FP_DIST_NEAR)
            fp = MAX_FP;
        else if (dist > FP_DIST_FAR)
            fp = 1.0;
        else
        {
            // Linear interpolation between tiers
            double t = (dist - FP_DIST_NEAR) / (FP_DIST_FAR - FP_DIST_NEAR);
            fp = MAX_FP - t * (MAX_FP - 1.0);
        }

        // Kill-shot override: find minimum fp that kills enemy
        if (e.Energy > 0 && e.Energy < 14.2) // 14.2 = max damage at fp=3
        {
            for (double kfp = MIN_FP; kfp <= MAX_FP; kfp += 0.1)
            {
                double dmg = 4 * kfp + (kfp > 1 ? 2 * (kfp - 1) : 0);
                if (dmg >= e.Energy)
                {
                    fp = kfp; // greedy: minimum power to secure the kill
                    break;
                }
            }
        }

        // Energy budget guard: never fire if it would put us below safe threshold
        // Exception: if we're already below safe, still allow minimum shots
        if (Energy - fp < ENERGY_SAFE && Energy > ENERGY_CRITICAL)
            fp = Math.Max(MIN_FP, Energy - ENERGY_SAFE);

        return Math.Max(MIN_FP, Math.Min(MAX_FP, fp));
    }

    // ── Angular velocity extrapolation ───────────────────────
    private void PredictPosition(ScannedBotEvent e, EnemyInfo info,
                                  double bulletSpeed, out double px, out double py)
    {
        px = e.X; py = e.Y;
        double dir = info.DirRad;
        double spd = e.Speed;
        double av  = info.AvRad; // smoothed angular velocity (rad/turn)

        for (int t = 1; t < PREDICT_MAX_ITER; t++)
        {
            // Bullet has to travel from our current position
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
        // Dynamic radius: expands with danger, contracts in 1v1 for aggression
        int alive       = _enemies.Values.Count(en => en.Alive);
        double danger   = Math.Min(_bullets.Count, 8); // cap influence
        double radius   = MIN_RADIUS
                        + (MAX_RADIUS - MIN_RADIUS) * (danger / (danger + 4.0));
        if (alive <= 1) radius *= 0.65; // 1v1: close in

        double bestX   = _destX, bestY = _destY;
        double bestG   = ComputeGravity(_destX, _destY);
        double angStep = 2 * Math.PI / GRAV_POINTS;

        for (int i = 0; i < GRAV_POINTS; i++)
        {
            double th = angStep * i + _rng.NextDouble() * angStep * 0.3; // slight jitter in angle
            double cx = X + radius * Math.Cos(th);
            double cy = Y + radius * Math.Sin(th);

            if (cx < WALL_MARGIN || cx > ArenaWidth  - WALL_MARGIN ||
                cy < WALL_MARGIN || cy > ArenaHeight - WALL_MARGIN) continue;

            double g = ComputeGravity(cx, cy);
            if (g < bestG) { bestG = g; bestX = cx; bestY = cy; }
        }

        // Only update destination if the new point is meaningfully better
        if (bestG < ComputeGravity(_destX, _destY) * DEST_IMPROVE_RATIO)
        {
            _destX = bestX;
            _destY = bestY;
        }

        // Navigate: minimal turn, max speed
        double bear  = NormalizeRelativeAngle(BearingTo(_destX, _destY));
        double bearR = bear * Math.PI / 180.0;

        // Use SetTurn + SetForward (non-blocking) so other commands can interleave
        SetTurnRight(bear);
        double moveDist = DistanceTo(_destX, _destY);

        // If we need to turn a lot, it's faster to go backward (reverse 180)
        if (Math.Abs(bear) > 90)
        {
            SetTurnRight(bear - Math.Sign(bear) * 180); // turn to face backward
            SetForward(-moveDist);                       // then reverse
        }
        else
        {
            SetForward(moveDist);
        }
    }

    // ── Gravity field ────────────────────────────────────────
    private double ComputeGravity(double cx, double cy)
    {
        double g = 0;

        // Enemies: repulsion weighted by their energy (more energy = more dangerous)
        foreach (var kv in _enemies)
        {
            if (!kv.Value.Alive) continue;
            double d2 = D2(cx, cy, kv.Value.X, kv.Value.Y) + 1e-6;
            double w  = 0.5 + kv.Value.Energy / 100.0;
            g += GRAV_ENEMY * w / d2;
        }

        // Danger bullets: proximity to bullet trajectory line
        foreach (var b in _bullets)
        {
            double lx2 = b.X + Math.Cos(b.Dir * Math.PI / 180) * 9999;
            double ly2 = b.Y + Math.Sin(b.Dir * Math.PI / 180) * 9999;
            double ld  = LinePointDist(cx, cy, b.X, b.Y, lx2, ly2);
            g += GRAV_BULLET * b.Pwr / (ld * ld + 1.0);
        }

        // Corner repulsion (stay away from all four corners)
        g += GRAV_CORNER / (D2(cx, cy, 0,          0)           + 1.0);
        g += GRAV_CORNER / (D2(cx, cy, ArenaWidth,  0)           + 1.0);
        g += GRAV_CORNER / (D2(cx, cy, 0,          ArenaHeight)  + 1.0);
        g += GRAV_CORNER / (D2(cx, cy, ArenaWidth,  ArenaHeight)  + 1.0);

        // Small random jitter prevents local-minimum freezing
        g += _rng.NextDouble() * GRAV_JITTER;

        return g;
    }

    // ── Greedy target selection ──────────────────────────────
    private void SelectTarget()
    {
        double best = double.NegativeInfinity;
        int    id   = -1;

        foreach (var kv in _enemies)
        {
            if (!kv.Value.Alive) continue;
            EnemyInfo en = kv.Value;
            double dist  = DistanceTo(en.X, en.Y);

            // Greedy score: low dist + low HP = high priority
            double score = W_DIST / (dist + 1.0) + W_HP / (en.Energy + 1.0);

            // Kill bonus: can we kill this turn?
            double maxDmg = 4 * MAX_FP + 2 * (MAX_FP - 1); // = 14
            if (en.Energy <= maxDmg) score += W_KILL;

            if (score > best) { best = score; id = kv.Key; }
        }

        _targetId = id;
    }

    // ── Events ───────────────────────────────────────────────
    public override void OnHitByBullet(HitByBulletEvent e)
    {
        // Actual hit → immediate perpendicular escape (overrides current move)
        double esc = SAG_BASE + e.Bullet.Power * SAG_FP_SCALE;
        double side = _rng.Next(2) == 0 ? 90 : -90;
        double perp = NormalizeRelativeAngle(CalcBearing(e.Bullet.Direction)) + side;
        SetTurnRight(perp);
        SetForward(_survival ? esc * 0.5 : esc);
        _sagLock = SAG_LOCK_TURNS;
    }

    public override void OnHitWall(HitWallEvent e)
    {
        // Back off hard, then let anti-gravity take over
        SetBack(50);
        SetTurnRight(90);
        _sagLock = SAG_LOCK_TURNS / 2;
    }

    public override void OnHitBot(HitBotEvent e)
    {
        if (_enemies.TryGetValue(e.VictimId, out EnemyInfo en) && en.Energy < RAM_ENERGY_THRESH)
            SetForward(40); // keep ramming if enemy almost dead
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

    // ── Bullet simulation ────────────────────────────────────
    private void AdvanceBullets()
    {
        for (int i = _bullets.Count - 1; i >= 0; i--)
        {
            DangerBullet b = _bullets[i];
            double rad = b.Dir * Math.PI / 180.0;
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

// ── Enemy state ──────────────────────────────────────────────
public class EnemyInfo
{
    public double X, Y, Energy, Speed;
    public double DirRad;  // current heading in radians
    public double AvRad;   // smoothed angular velocity (rad/turn)
    public bool   Alive = true;

    double _prevDirRad = double.NaN;

    public void Update(ScannedBotEvent e, double emaAlpha)
    {
        X      = e.X;
        Y      = e.Y;
        Energy = e.Energy;
        Speed  = e.Speed;

        double newDir = e.Direction * Math.PI / 180.0;

        if (!double.IsNaN(_prevDirRad))
        {
            double delta = newDir - _prevDirRad;
            // Normalize to [-π, π]
            while (delta >  Math.PI) delta -= 2 * Math.PI;
            while (delta < -Math.PI) delta += 2 * Math.PI;
            // EMA smoothing: reduces noise from scan gaps
            AvRad = emaAlpha * delta + (1 - emaAlpha) * AvRad;
        }
        _prevDirRad = newDir;
        DirRad      = newDir;
    }
}

// ── Danger bullet ────────────────────────────────────────────
public struct DangerBullet
{
    public double X, Y, Spd, Dir, Pwr;
}