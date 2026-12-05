using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace AgentPC
{
    /// A climbable column (ladder, vines…) the bot will use to change level.
    public class LadderPlan
    {
        public int X, Z;
        public int BottomY;   // lowest climbable block (bot stands in this cell at the bottom)
        public int TopY;      // highest climbable block
        public bool Up;
        public Vec3d Approach; // where to walk before climbing
        public Vec3d Exit;     // where to stand after climbing
        public Vec3d ColumnCenter(double y) => new(X + 0.5, y, Z + 0.5);
        public override string ToString() => $"ladder at {X},{BottomY}..{TopY},{Z} going {(Up ? "up" : "down")}";
    }

    public class ClimbState
    {
        public LadderPlan Plan;
        public long DeadlineMs;
        public bool Exiting;
    }

    /// The vanilla A* only steps up one block or drops a few, so a ladder shaft is "no path".
    /// This finds a climbable column linking the bot's level to the goal's level.
    public static class Ladders
    {
        const int SearchRadius = 24;
        const int MaxSpan = 64;

        static bool Collides(IBlockAccessor ba, BlockPos p)
        {
            var boxes = ba.GetBlock(p).GetCollisionBoxes(ba, p);
            return boxes != null && boxes.Length > 0;
        }

        static bool Climbable(IBlockAccessor ba, BlockPos p) => ba.GetBlock(p).IsClimbable(p);

        /// Feet and head free, something solid underfoot (or a climbable block, which also holds you).
        static bool Standable(IBlockAccessor ba, BlockPos feet)
        {
            var head = feet.UpCopy();
            bool feetFree = !Collides(ba, feet) || Climbable(ba, feet);
            bool headFree = !Collides(ba, head) || Climbable(ba, head);
            var below = feet.DownCopy();
            return feetFree && headFree && (Collides(ba, below) || Climbable(ba, below));
        }

        static double H(double ax, double az, double bx, double bz) => Math.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz));

        /// The standable cell at level y next to (or above) the column, closest to `toward`.
        static Vec3d Landing(IBlockAccessor ba, int x, int y, int z, int dim, Vec3d toward)
        {
            Vec3d best = null;
            double bestD = double.MaxValue;
            foreach (var (dx, dz) in new[] { (0, 0), (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                var p = new BlockPos(x + dx, y, z + dz, dim);
                if (!Standable(ba, p) || (dx == 0 && dz == 0 && Climbable(ba, p))) continue;
                double d = H(p.X + 0.5, p.Z + 0.5, toward.X, toward.Z);
                if (d < bestD) { bestD = d; best = new Vec3d(p.X + 0.5, y, p.Z + 0.5); }
            }
            return best;
        }

        public static LadderPlan Find(IWorldAccessor world, Entity bot, Vec3d goal, int skipX = int.MinValue, int skipZ = int.MinValue)
        {
            var ba = world.BlockAccessor;
            int dim = bot.Pos.Dimension;
            int by = (int)Math.Floor(bot.Pos.Y + 0.01);
            int gy = (int)Math.Floor(goal.Y + 0.01);
            if (Math.Abs(gy - by) < 2) return null;
            bool up = gy > by;
            int yMin = Math.Min(by, gy) - 3, yMax = Math.Min(Math.Max(by, gy) + 3, Math.Min(by, gy) + MaxSpan);
            int bx = (int)Math.Floor(bot.Pos.X), bz = (int)Math.Floor(bot.Pos.Z);

            LadderPlan best = null;
            double bestScore = double.MaxValue;
            var p = new BlockPos(dim);

            for (int x = bx - SearchRadius; x <= bx + SearchRadius; x++)
            for (int z = bz - SearchRadius; z <= bz + SearchRadius; z++)
            {
                if (x == skipX && z == skipZ) continue;
                int y = yMin;
                while (y <= yMax)
                {
                    p.Set(x, y, z);
                    if (!Climbable(ba, p)) { y++; continue; }
                    int bottom = y;
                    while (y + 1 <= yMax + MaxSpan && Climbable(ba, p.Set(x, y + 1, z))) y++;
                    int top = y;
                    y++;
                    if (top - bottom < 1) continue;

                    // Up: bottom must be roughly at the bot's level and the top must gain height.
                    // Down: top exit must be roughly at the bot's level and the bottom must lose height.
                    LadderPlan plan;
                    if (up)
                    {
                        if (Math.Abs(bottom - by) > 2 || top + 1 <= by + 1) continue;
                        var exit = Landing(ba, x, top + 1, z, dim, goal);
                        if (exit == null) continue;
                        plan = new LadderPlan { X = x, Z = z, BottomY = bottom, TopY = top, Up = true,
                                                Approach = new Vec3d(x + 0.5, bottom, z + 0.5), Exit = exit };
                    }
                    else
                    {
                        if (Math.Abs(top + 1 - by) > 2 || bottom >= by - 1) continue;
                        var entry = Landing(ba, x, top + 1, z, dim, bot.Pos.XYZ);
                        if (entry == null) continue;
                        plan = new LadderPlan { X = x, Z = z, BottomY = bottom, TopY = top, Up = false,
                                                Approach = entry, Exit = new Vec3d(x + 0.5, bottom, z + 0.5) };
                    }

                    double endY = up ? top + 1 : bottom;
                    double score = H(bot.Pos.X, bot.Pos.Z, x + 0.5, z + 0.5)
                                 + H(x + 0.5, z + 0.5, goal.X, goal.Z)
                                 + Math.Abs(endY - goal.Y) * 2;
                    if (score < bestScore) { bestScore = score; best = plan; }
                }
            }
            return best;
        }

        /// Drives the bot up or down the column. Returns null while climbing, else a final status.
        public static string Tick(EntityAgent e, ClimbState st, float climbSpeed, long nowMs)
        {
            var plan = st.Plan;
            var pos = e.Pos;
            var wv = e.Controls.WalkVector;
            if (nowMs > st.DeadlineMs) { wv.Set(0, 0, 0); return "stuck on ladder"; }

            double cx = Math.Clamp((plan.X + 0.5 - pos.X) * 0.15, -0.02, 0.02);
            double cz = Math.Clamp((plan.Z + 0.5 - pos.Z) * 0.15, -0.02, 0.02);

            if (plan.Up)
            {
                double exitY = plan.TopY + 1;
                if (!st.Exiting && pos.Y < exitY + 0.05)
                {
                    wv.Set(cx, climbSpeed, cz);
                    return null;
                }
                st.Exiting = true;
                double dx = plan.Exit.X - pos.X, dz = plan.Exit.Z - pos.Z, d = Math.Sqrt(dx * dx + dz * dz);
                if (d < 0.35 && e.OnGround) { wv.Set(0, 0, 0); return "done"; }
                // Keep a little lift so the bot clears the lip, then walk onto the landing.
                wv.Set(dx / Math.Max(d, 0.01) * 0.03, pos.Y < exitY + 0.3 ? climbSpeed * 0.5 : 0, dz / Math.Max(d, 0.01) * 0.03);
                NpcManager.FaceTowards(e, plan.Exit.AddCopy(0, e.LocalEyePos.Y, 0));
                return null;
            }
            else
            {
                if (e.OnGround && pos.Y <= plan.BottomY + 0.2) { wv.Set(0, 0, 0); return "done"; }
                bool overColumn = Math.Abs(plan.X + 0.5 - pos.X) < 0.35 && Math.Abs(plan.Z + 0.5 - pos.Z) < 0.35;
                if (!overColumn && pos.Y > plan.TopY + 0.5)
                {
                    // Step from the landing into the shaft.
                    double dx = plan.X + 0.5 - pos.X, dz = plan.Z + 0.5 - pos.Z, d = Math.Sqrt(dx * dx + dz * dz);
                    wv.Set(dx / Math.Max(d, 0.01) * 0.02, 0, dz / Math.Max(d, 0.01) * 0.02);
                    return null;
                }
                wv.Set(cx, -climbSpeed, cz);
                return null;
            }
        }
    }
}
