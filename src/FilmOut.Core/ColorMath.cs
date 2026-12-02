namespace FilmOut.Core;

public static class ColorMath
{
    /// <summary>Code value (0–1) to linear light.</summary>
    public static double Decode(double v, SourceEncoding encoding)
    {
        v = Math.Clamp(v, 0, 1);
        return encoding switch
        {
            SourceEncoding.Srgb => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4),
            SourceEncoding.Gamma22 => Math.Pow(v, 2.2),
            SourceEncoding.Gamma24 => Math.Pow(v, 2.4),
            _ => v,
        };
    }

    /// <summary>Linear light (0–1) to code value.</summary>
    public static double Encode(double v, SourceEncoding encoding)
    {
        v = Math.Clamp(v, 0, 1);
        return encoding switch
        {
            SourceEncoding.Srgb => v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055,
            SourceEncoding.Gamma22 => Math.Pow(v, 1 / 2.2),
            SourceEncoding.Gamma24 => Math.Pow(v, 1 / 2.4),
            _ => v,
        };
    }

    private static readonly Dictionary<SourceEncoding, float[]> s_decodeTables = new();

    /// <summary>Linear light for every 16-bit code value, for fast decoding of whole images.</summary>
    public static float[] DecodeTable(SourceEncoding encoding)
    {
        lock (s_decodeTables)
        {
            if (!s_decodeTables.TryGetValue(encoding, out var table))
            {
                table = new float[65536];
                for (int i = 0; i < table.Length; i++) table[i] = (float)Decode(i / 65535.0, encoding);
                s_decodeTables[encoding] = table;
            }
            return table;
        }
    }

    public static CaptureEncoding ToCaptureEncoding(SourceEncoding encoding) => encoding switch
    {
        SourceEncoding.Srgb => CaptureEncoding.Srgb,
        SourceEncoding.Linear => CaptureEncoding.Linear,
        _ => CaptureEncoding.Gamma22,
    };

    public readonly record struct Lab(double L, double A, double B);

    /// <summary>CIE Lab (D65) of a colour given as code values, assuming sRGB/Rec.709 primaries.</summary>
    public static Lab ToLab(double r, double g, double b, SourceEncoding encoding)
    {
        double lr = Decode(r, encoding), lg = Decode(g, encoding), lb = Decode(b, encoding);
        double x = (0.4124 * lr + 0.3576 * lg + 0.1805 * lb) / 0.95047;
        double y = 0.2126 * lr + 0.7152 * lg + 0.0722 * lb;
        double z = (0.0193 * lr + 0.1192 * lg + 0.9505 * lb) / 1.08883;
        double fx = F(x), fy = F(y), fz = F(z);
        return new Lab(116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));

        static double F(double t) => t > 216.0 / 24389 ? Math.Cbrt(t) : (24389.0 / 27 * t + 16) / 116;
    }

    public static double DeltaE2000(Lab p, Lab q)
    {
        const double Pow25To7 = 6103515625.0;
        double c1 = Math.Sqrt(p.A * p.A + p.B * p.B), c2 = Math.Sqrt(q.A * q.A + q.B * q.B);
        double cBar7 = Math.Pow((c1 + c2) / 2, 7);
        double g = 0.5 * (1 - Math.Sqrt(cBar7 / (cBar7 + Pow25To7)));
        double a1 = (1 + g) * p.A, a2 = (1 + g) * q.A;
        double c1p = Math.Sqrt(a1 * a1 + p.B * p.B), c2p = Math.Sqrt(a2 * a2 + q.B * q.B);
        double h1p = Hue(p.B, a1), h2p = Hue(q.B, a2);

        double dLp = q.L - p.L, dCp = c2p - c1p;
        double dhp = 0;
        if (c1p * c2p != 0)
        {
            dhp = h2p - h1p;
            if (dhp > 180) dhp -= 360;
            else if (dhp < -180) dhp += 360;
        }
        double dHp = 2 * Math.Sqrt(c1p * c2p) * Math.Sin(Rad(dhp / 2));

        double lBarP = (p.L + q.L) / 2, cBarP = (c1p + c2p) / 2;
        double hBarP = h1p + h2p;
        if (c1p * c2p != 0)
        {
            hBarP = Math.Abs(h1p - h2p) <= 180 ? (h1p + h2p) / 2
                : h1p + h2p < 360 ? (h1p + h2p + 360) / 2
                : (h1p + h2p - 360) / 2;
        }

        double t = 1 - 0.17 * Math.Cos(Rad(hBarP - 30)) + 0.24 * Math.Cos(Rad(2 * hBarP))
                 + 0.32 * Math.Cos(Rad(3 * hBarP + 6)) - 0.20 * Math.Cos(Rad(4 * hBarP - 63));
        double dTheta = 30 * Math.Exp(-Math.Pow((hBarP - 275) / 25, 2));
        double cBarP7 = Math.Pow(cBarP, 7);
        double rc = 2 * Math.Sqrt(cBarP7 / (cBarP7 + Pow25To7));
        double sl = 1 + 0.015 * Math.Pow(lBarP - 50, 2) / Math.Sqrt(20 + Math.Pow(lBarP - 50, 2));
        double sc = 1 + 0.045 * cBarP;
        double sh = 1 + 0.015 * cBarP * t;
        double rt = -Math.Sin(Rad(2 * dTheta)) * rc;

        double l = dLp / sl, c = dCp / sc, h = dHp / sh;
        return Math.Sqrt(l * l + c * c + h * h + rt * c * h);

        static double Hue(double b, double a)
        {
            if (a == 0 && b == 0) return 0;
            double deg = Math.Atan2(b, a) * 180 / Math.PI;
            return deg < 0 ? deg + 360 : deg;
        }

        static double Rad(double degrees) => degrees * Math.PI / 180;
    }

    public static double DeltaE2000(ReadOnlySpan<double> a, ReadOnlySpan<double> b, SourceEncoding encoding) =>
        DeltaE2000(ToLab(a[0], a[1], a[2], encoding), ToLab(b[0], b[1], b[2], encoding));
}
