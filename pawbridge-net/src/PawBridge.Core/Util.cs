using System.Globalization;

namespace PawBridge;

/// <summary>Formatting that matches the Python version's text output.</summary>
public static class Py
{
    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>Python's repr() of a float: shortest round-trip digits, always with a
    /// decimal point or an exponent.</summary>
    public static string Repr(double v)
    {
        if (double.IsNaN(v)) return "nan";
        if (double.IsInfinity(v)) return v > 0 ? "inf" : "-inf";
        if (v == Math.Floor(v) && Math.Abs(v) < 1e16)
            return v.ToString("F0", Ci) + ".0";
        var s = v.ToString("R", Ci);
        int e = s.IndexOf('E');
        if (e >= 0)
        {
            var mant = s[..e];
            var exp = int.Parse(s[(e + 1)..], Ci);
            s = mant + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", Ci);
        }
        return s;
    }

    /// <summary>"%.{digits}f".</summary>
    public static string F(double v, int digits) => v.ToString("F" + digits, Ci);

    /// <summary>"%d" of a rounded value (Python's round: half to even).</summary>
    public static string Round0(double v) => Math.Round(v, MidpointRounding.ToEven).ToString("F0", Ci);
}

/// <summary>Gives memory back between the big steps: a 4K texture set's work makes hundreds
/// of megabytes of large arrays, which the collector otherwise keeps around for a while.</summary>
public static class Memory
{
    public static void Release()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
}
