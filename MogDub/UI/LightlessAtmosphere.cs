using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace MogDub.UI;

internal sealed class LightlessAtmosphere
{
    private const int MaxSparks = 16;
    private const float BaseDotSpacing = 8f;
    private const float BaseEdgeFade = 24f;

    private struct Spark
    {
        public Vector2 Position;
        public Vector2 Velocity;
        public float Life;
        public float MaxLife;
        public float Size;
        public float Twinkle;
        public bool Shooting;
        public Vector2[]? Trail;
        public int TrailHead;
        public int TrailCount;
    }

    private readonly List<Spark> sparks = new(MaxSparks + 4);
    private readonly Random random = new();
    private float spawnTimer;

    public void Reset()
    {
        if (this.sparks.Count > 0)
        {
            this.sparks.Clear();
        }

        this.spawnTimer = 0f;
    }

    public static void DrawBackdrop()
    {
        var min = ImGui.GetWindowPos();
        var max = min + ImGui.GetWindowSize();
        if (max.X <= min.X || max.Y <= min.Y)
        {
            return;
        }

        ImGuiHelpers.PrependBlurBehind(
            ImGui.GetWindowDrawList(),
            min,
            max,
            2.5f,
            ImGui.GetStyle().WindowRounding,
            noiseOpacity: 0.10f * ImGui.GetStyle().Alpha);
    }

    public void DrawWindowAtmosphere(UiTheme theme)
    {
        var origin = ImGui.GetWindowPos();
        var min = origin + ImGui.GetWindowContentRegionMin();
        var max = origin + ImGui.GetWindowContentRegionMax();
        if (max.X <= min.X + 4f || max.Y <= min.Y + 4f)
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        drawList.PushClipRect(min, max, true);
        DrawDots(drawList, min, max, theme);
        this.UpdateAndDrawSparks(drawList, min, max - min, theme);
        drawList.PopClipRect();
    }

    private static void DrawDots(ImDrawListPtr drawList, Vector2 min, Vector2 max, UiTheme theme)
    {
        var scale = MathF.Max(ImGuiHelpers.GlobalScale, 0.5f);
        var spacing = BaseDotSpacing * scale;
        var radius = 0.75f * scale;
        var inset = 3f * scale;
        var alpha = ImGui.GetStyle().Alpha;
        var dotBase = theme.AtmosphereDotColor;
        var color = ImGui.ColorConvertFloat4ToU32(dotBase with { W = dotBase.W * alpha });

        for (var y = min.Y + inset; y < max.Y - inset; y += spacing)
        {
            for (var x = min.X + inset; x < max.X - inset; x += spacing)
            {
                drawList.AddRectFilled(
                    new Vector2(x - radius, y - radius),
                    new Vector2(x + radius, y + radius),
                    color);
            }
        }
    }

    private void UpdateAndDrawSparks(ImDrawListPtr drawList, Vector2 origin, Vector2 size, UiTheme theme)
    {
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var scale = MathF.Max(ImGuiHelpers.GlobalScale, 0.5f);
        var windowAlpha = ImGui.GetStyle().Alpha;
        var edgeFade = BaseEdgeFade * scale;

        this.spawnTimer += dt;
        if (this.spawnTimer > 0.32f && this.sparks.Count < MaxSparks)
        {
            this.SpawnTwinkle(size, scale);
            this.spawnTimer = 0f;
        }

        if (this.random.NextDouble() < 0.004)
        {
            this.SpawnShooting(size, scale);
        }

        for (var i = this.sparks.Count - 1; i >= 0; i--)
        {
            var spark = this.sparks[i];
            if (spark.Shooting && spark.Trail is not null)
            {
                spark.Trail[spark.TrailHead] = spark.Position;
                spark.TrailHead = (spark.TrailHead + 1) % spark.Trail.Length;
                if (spark.TrailCount < spark.Trail.Length)
                {
                    spark.TrailCount++;
                }
            }

            spark.Position += spark.Velocity * dt;
            spark.Life -= dt;
            spark.Twinkle += dt * 3.2f;

            var outside = spark.Position.X < -30f * scale ||
                          spark.Position.Y < -30f * scale ||
                          spark.Position.X > size.X + (30f * scale) ||
                          spark.Position.Y > size.Y + (30f * scale);
            if (spark.Life <= 0f || (spark.Shooting && outside))
            {
                this.sparks.RemoveAt(i);
                continue;
            }

            if (!spark.Shooting)
            {
                if (spark.Position.X < 0f || spark.Position.X > size.X)
                {
                    spark.Velocity.X = -spark.Velocity.X;
                    spark.Position.X = Math.Clamp(spark.Position.X, 0f, size.X);
                }

                if (spark.Position.Y < 0f || spark.Position.Y > size.Y)
                {
                    spark.Velocity.Y = -spark.Velocity.Y;
                    spark.Position.Y = Math.Clamp(spark.Position.Y, 0f, size.Y);
                }
            }

            this.sparks[i] = spark;

            var lifeFade = Math.Clamp(MathF.Min(spark.Life, spark.MaxLife - spark.Life) / 0.35f, 0f, 1f);
            var edge = EdgeFade(spark.Position, size, edgeFade);
            var alpha = lifeFade * edge * windowAlpha;
            if (alpha <= 0.01f)
            {
                continue;
            }

            if (spark.Shooting)
            {
                DrawShooting(drawList, origin, spark, alpha, scale, theme);
            }
            else
            {
                var twinkle = alpha * (0.42f + (0.52f * (0.5f + (0.5f * MathF.Sin(spark.Twinkle)))));
                var sparkCol = theme.AtmosphereSparkColor;
                drawList.AddCircleFilled(
                    origin + spark.Position,
                    spark.Size,
                    ImGui.ColorConvertFloat4ToU32(sparkCol with { W = sparkCol.W * twinkle }),
                    8);
            }
        }
    }

    private static void DrawShooting(ImDrawListPtr drawList, Vector2 origin, Spark spark, float alpha, float scale, UiTheme theme)
    {
        if (spark.Trail is null || spark.TrailCount < 2)
        {
            return;
        }

        var glowBase = theme.AtmosphereTrailGlowColor;
        var coreBase = theme.AtmosphereTrailCoreColor;
        var length = spark.Trail.Length;
        for (var t = 1; t < spark.TrailCount; t++)
        {
            var along = t / (float)spark.TrailCount;
            var trailAlpha = (1f - along) * alpha;
            var width = (((1f - along) * 2.0f) + 0.55f) * scale;
            var newer = (spark.TrailHead - t + length) % length;
            var older = (spark.TrailHead - t - 1 + length) % length;
            var a = origin + spark.Trail[newer];
            var b = origin + spark.Trail[older];

            drawList.AddLine(
                a,
                b,
                ImGui.ColorConvertFloat4ToU32(glowBase with { W = glowBase.W * trailAlpha }),
                width + (2.2f * scale));
            drawList.AddLine(
                a,
                b,
                ImGui.ColorConvertFloat4ToU32(coreBase with { W = coreBase.W * trailAlpha }),
                width);
        }
    }

    private void SpawnTwinkle(Vector2 size, float scale)
    {
        var maxLife = 2.4f + ((float)this.random.NextDouble() * 2.2f);
        this.sparks.Add(new Spark
        {
            Position = new Vector2((float)this.random.NextDouble() * size.X, (float)this.random.NextDouble() * size.Y),
            Velocity = new Vector2((((float)this.random.NextDouble() * 8f) - 4f) * scale, (((float)this.random.NextDouble() * 6f) - 3f) * scale),
            Life = maxLife,
            MaxLife = maxLife,
            Size = (0.7f + ((float)this.random.NextDouble() * 0.8f)) * scale,
            Twinkle = (float)this.random.NextDouble() * 6f,
        });
    }

    private void SpawnShooting(Vector2 size, float scale)
    {
        var fromTop = this.random.NextDouble() < 0.5;
        var position = fromTop
            ? new Vector2((float)this.random.NextDouble() * size.X, -8f * scale)
            : new Vector2(-8f * scale, (float)this.random.NextDouble() * size.Y * 0.7f);
        var velocity = fromTop
            ? new Vector2((70f + ((float)this.random.NextDouble() * 50f)) * scale, (46f + ((float)this.random.NextDouble() * 30f)) * scale)
            : new Vector2((90f + ((float)this.random.NextDouble() * 40f)) * scale, (28f + ((float)this.random.NextDouble() * 24f)) * scale);

        this.sparks.Add(new Spark
        {
            Position = position,
            Velocity = velocity,
            Life = 1.3f,
            MaxLife = 1.3f,
            Size = 1.4f * scale,
            Shooting = true,
            Trail = new Vector2[12],
        });
    }

    private static float EdgeFade(Vector2 position, Vector2 size, float distance)
    {
        if (distance <= 0.01f)
        {
            return 1f;
        }

        var x = MathF.Min(position.X, size.X - position.X);
        var y = MathF.Min(position.Y, size.Y - position.Y);
        return Math.Clamp(MathF.Min(x, y) / distance, 0f, 1f);
    }
}
