using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;

namespace BDraftCompanion;

/// <summary>캡처한 화면이나 불러온 스크린샷의 BGRA 사본(줄 사이 여백 없음).</summary>
internal sealed class Frame
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Bgra { get; }

    public Frame(int width, int height, byte[] bgra)
    {
        Width = width;
        Height = height;
        Bgra = bgra;
    }

    public static Frame FromBitmap(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = bmp.Width * 4;
            var buf = new byte[row * bmp.Height];
            for (var y = 0; y < bmp.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, buf, y * row, row);
            }
            return new Frame(bmp.Width, bmp.Height, buf);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public Bitmap ToBitmap()
    {
        var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < Height; y++)
            {
                Marshal.Copy(Bgra, y * Width * 4, data.Scan0 + y * data.Stride, Width * 4);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    public static Frame Load(string path)
    {
        using var bmp = new Bitmap(path);
        return FromBitmap(bmp);
    }

    /// <summary>쌍선형 표본(B, G, R · 0~255), 화면 밖은 가장자리 값.</summary>
    public void Sample(double x, double y, out float b, out float g, out float r)
    {
        x = Math.Clamp(x, 0, Width - 1.001);
        y = Math.Clamp(y, 0, Height - 1.001);
        var x0 = (int)x;
        var y0 = (int)y;
        var fx = (float)(x - x0);
        var fy = (float)(y - y0);
        var i00 = (y0 * Width + x0) * 4;
        var i10 = i00 + 4;
        var i01 = i00 + Width * 4;
        var i11 = i01 + 4;
        float Lerp(int c) =>
            (Bgra[i00 + c] * (1 - fx) + Bgra[i10 + c] * fx) * (1 - fy) +
            (Bgra[i01 + c] * (1 - fx) + Bgra[i11 + c] * fx) * fy;
        b = Lerp(0);
        g = Lerp(1);
        r = Lerp(2);
    }

    public Frame Crop(Rectangle r)
    {
        r.Intersect(new Rectangle(0, 0, Width, Height));
        var buf = new byte[r.Width * r.Height * 4];
        for (var y = 0; y < r.Height; y++)
        {
            Buffer.BlockCopy(Bgra, ((r.Y + y) * Width + r.X) * 4, buf, y * r.Width * 4, r.Width * 4);
        }
        return new Frame(r.Width, r.Height, buf);
    }
}

/// <summary>
/// 고정 크기 색 조각을 평균을 뺀 단위 벡터로 만들어 내적(정규화 상관)으로 견준다.
/// 언어 모델 · 외부 라이브러리 없이 초상 그림을 대조하는 데 쓴다.
/// </summary>
internal static class Patch
{
    public const int Side = 24;
    public const int Length = Side * Side * 3;

    /// <summary>
    /// 중심 (cx, cy) · 반변 half인 정사각형을 Side×Side로 표본한다.
    /// [bandTop, bandBottom]은 정사각형 안에서 쓸 세로 띠(0~1) — 밴 칸 아래 자물쇠를 빼는 데 쓴다.
    /// 무늬가 거의 없는 조각은 0 벡터(어느 틀과도 0점).
    /// </summary>
    public static float[] Square(Frame f, double cx, double cy, double half, double bandTop = 0, double bandBottom = 1)
    {
        var v = new float[Length];
        var top = cy - half + 2 * half * bandTop;
        var height = 2 * half * (bandBottom - bandTop);
        var k = 0;
        for (var j = 0; j < Side; j++)
        {
            var y = top + (j + 0.5) * height / Side;
            for (var i = 0; i < Side; i++)
            {
                var x = cx - half + (i + 0.5) * 2 * half / Side;
                f.Sample(x, y, out var b, out var g, out var r);
                v[k++] = b;
                v[k++] = g;
                v[k++] = r;
            }
        }
        Normalize(v);
        return v;
    }

    /// <summary>중심 (cx, cy) · 반폭 halfW · 반높이 halfH인 직사각형을 nx×ny로 표본한다(고정 화면 조각 대조용).</summary>
    public static float[] Rect(Frame f, double cx, double cy, double halfW, double halfH, int nx, int ny) =>
        Rect(f, cx, cy, halfW, halfH, nx, ny, out _);

    /// <param name="contrast">정규화하기 전의 표준편차(0~255 척도) — 상관은 어두워져도 그대로라, 창 뒤로 어두워진 화면은 이것으로 가른다.</param>
    public static float[] Rect(Frame f, double cx, double cy, double halfW, double halfH, int nx, int ny, out float contrast)
    {
        var v = new float[nx * ny * 3];
        var k = 0;
        for (var j = 0; j < ny; j++)
        {
            var y = cy - halfH + (j + 0.5) * 2 * halfH / ny;
            for (var i = 0; i < nx; i++)
            {
                var x = cx - halfW + (i + 0.5) * 2 * halfW / nx;
                f.Sample(x, y, out var b, out var g, out var r);
                v[k++] = b;
                v[k++] = g;
                v[k++] = r;
            }
        }
        contrast = Normalize(v);
        return v;
    }

    /// <summary>평균을 빼고 길이 1로. 돌려주는 값 = 정규화하기 전의 표준편차.</summary>
    public static float Normalize(float[] v)
    {
        var mean = 0f;
        foreach (var x in v)
        {
            mean += x;
        }
        mean /= v.Length;
        var ss = 0f;
        for (var i = 0; i < v.Length; i++)
        {
            v[i] -= mean;
            ss += v[i] * v[i];
        }
        var norm = MathF.Sqrt(ss);
        var std = norm / MathF.Sqrt(v.Length);
        // 표준편차 4 미만(0~255 척도) = 무늬 없는 칸
        if (norm < 4f * MathF.Sqrt(v.Length))
        {
            Array.Clear(v);
            return std;
        }
        for (var i = 0; i < v.Length; i++)
        {
            v[i] /= norm;
        }
        return std;
    }

    public static float Dot(float[] a, float[] b)
    {
        var sum = Vector<float>.Zero;
        var i = 0;
        var w = Vector<float>.Count;
        for (; i <= a.Length - w; i += w)
        {
            sum += new Vector<float>(a, i) * new Vector<float>(b, i);
        }
        var s = Vector.Dot(sum, Vector<float>.One);
        for (; i < a.Length; i++)
        {
            s += a[i] * b[i];
        }
        return s;
    }

    /// <summary>원의 둘레(반지름 radius)에서 고른 점들의 평균 밝기와 채도 — 차례 칸의 빛나는 테두리를 본다.</summary>
    public static (float Bright, float Blue, float Red) Ring(Frame f, double cx, double cy, double radius, int points = 48)
    {
        float sb = 0, sg = 0, sr = 0;
        for (var p = 0; p < points; p++)
        {
            var a = 2 * Math.PI * p / points;
            f.Sample(cx + radius * Math.Cos(a), cy + radius * Math.Sin(a), out var b, out var g, out var r);
            sb += b;
            sg += g;
            sr += r;
        }
        sb /= points;
        sg /= points;
        sr /= points;
        return ((sb + sg + sr) / 3f, sb - (sg + sr) / 2f, sr - (sg + sb) / 2f);
    }
}
