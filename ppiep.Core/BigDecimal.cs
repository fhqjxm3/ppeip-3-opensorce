using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace ppiep.Core;

public sealed class BigDecimal
{
    public BigInteger Mantissa { get; }
    public int Exponent { get; }
    private readonly int _zeroCoeffLen;

    public BigDecimal(BigInteger mantissa, int exponent)
        : this(mantissa, exponent, mantissa.IsZero ? 1 : Digits(mantissa)) { }

    private BigDecimal(BigInteger mantissa, int exponent, int coeffLen)
    {
        Mantissa = mantissa;
        Exponent = exponent;
        _zeroCoeffLen = mantissa.IsZero ? Math.Max(1, coeffLen) : Digits(mantissa);
    }

    public bool IsZero => Mantissa.IsZero;
    public int Sign => Mantissa.Sign;
    private int CoeffLen => Mantissa.IsZero ? _zeroCoeffLen : Digits(Mantissa);

    private static readonly List<BigInteger> Pow10Cache = new() { BigInteger.One };

    private static BigInteger Pow10(int n)
    {
        if (n < 0) throw new ArgumentOutOfRangeException(nameof(n));
        lock (Pow10Cache)
        {
            while (Pow10Cache.Count <= n) Pow10Cache.Add(Pow10Cache[Pow10Cache.Count - 1] * 10);
            return Pow10Cache[n];
        }
    }

    private static int Digits(BigInteger m) => m.IsZero ? 1 : BigInteger.Abs(m).ToString().Length;

    private static readonly Regex Pattern = new(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$", RegexOptions.Compiled);

    public static BigDecimal Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("empty decimal");
        var t = text.Trim();
        if (!Pattern.IsMatch(t)) throw new FormatException("invalid decimal");
        bool neg = t[0] == '-';
        string body = t.TrimStart('+', '-');
        int ePos = body.IndexOfAny(new[] { 'e', 'E' });
        string coef = ePos < 0 ? body : body.Substring(0, ePos);
        long expPart = 0;
        if (ePos >= 0 && !long.TryParse(body.Substring(ePos + 1), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out expPart))
            throw new FormatException("invalid decimal exponent");
        int dot = coef.IndexOf('.');
        string digits = dot < 0 ? coef : coef.Remove(dot, 1);
        int fracLen = dot < 0 ? 0 : coef.Length - dot - 1;
        var mant = BigInteger.Parse(digits, CultureInfo.InvariantCulture);
        if (neg) mant = -mant;
        long exp = expPart - fracLen;
        if (digits.Length > 200 || Math.Abs(exp) > 200) throw new FormatException("excessive decimal");
        return new BigDecimal(mant, (int)exp, digits.Length);
    }

    public BigDecimal Negate() => new(-Mantissa, Exponent, CoeffLen);

    public BigDecimal Add(BigDecimal other)
    {
        int emin = Math.Min(Exponent, other.Exponent);
        var m = Mantissa * Pow10(Exponent - emin) + other.Mantissa * Pow10(other.Exponent - emin);
        int len = Math.Max(CoeffLen + Exponent - emin, other.CoeffLen + other.Exponent - emin);
        return new BigDecimal(m, emin, len);
    }

    public BigDecimal Subtract(BigDecimal other) => Add(other.Negate());

        public bool ValueEquals(BigDecimal other)
    {
        if (IsZero || other.IsZero) return IsZero && other.IsZero;
        var (m1, e1) = Normalize(Mantissa, Exponent);
        var (m2, e2) = Normalize(other.Mantissa, other.Exponent);
        return m1 == m2 && e1 == e2;
    }

    private static (BigInteger Mantissa, int Exponent) Normalize(BigInteger m, int e)
    {
        while (m % 10 == 0) { m /= 10; e++; }
        return (m, e);
    }

        public BigDecimal Divide(BigDecimal divisor, int precision, out bool rounded)
    {
        if (precision < 1) throw new ArgumentOutOfRangeException(nameof(precision));
        if (divisor.IsZero) throw new DivideByZeroException();
        rounded = false;
        int idealExp = Exponent - divisor.Exponent;
        if (IsZero)
        {
            int zlen = idealExp <= 0 ? 1 - idealExp : 1;
            return new BigDecimal(BigInteger.Zero, idealExp, zlen);
        }

        int sign = Mantissa.Sign * divisor.Mantissa.Sign;
        var ma = BigInteger.Abs(Mantissa);
        var mb = BigInteger.Abs(divisor.Mantissa);
        var g = BigInteger.GreatestCommonDivisor(ma, mb);
        var ra = ma / g;
        var rb = mb / g;

        int v2 = 0, v5 = 0;
        var t = rb;
        while (t % 2 == 0) { t /= 2; v2++; }
        while (t % 5 == 0) { t /= 5; v5++; }
        if (t == BigInteger.One)
        {
            int k = Math.Max(v2, v5);
            var m = ra * Pow10(k) / rb;
            int e = idealExp - k;
            if (Digits(m) <= precision) return new BigDecimal(sign * m, e);
            int drop = Digits(m) - precision;
            var pow = Pow10(drop);
            var stem = m / pow;
            var rem = m % pow;
            var half = pow / 2;
            if (rem > half || (rem == half && !stem.IsEven)) stem += 1;
            if (Digits(stem) > precision) { stem /= 10; e++; }
            rounded = true;
            return new BigDecimal(sign * stem, e - drop);
        }

        int s = precision + 1 - (Digits(ma) - Digits(mb));
        BigInteger q, r;
        ComputeScaled(ma, mb, s, out q, out r);
        while (Digits(q) > precision + 1) { s--; ComputeScaled(ma, mb, s, out q, out r); }
        while (Digits(q) < precision + 1) { s++; ComputeScaled(ma, mb, s, out q, out r); }
        int exp = idealExp - s + 1;
        var guard = q % 10;
        var stem2 = q / 10;
        bool sticky = !r.IsZero;
        bool up = guard > 5 || (guard == 5 && (sticky || !stem2.IsEven));
        if (up) stem2 += 1;
        if (Digits(stem2) > precision) { stem2 /= 10; exp++; }
        rounded = true;
        return new BigDecimal(sign * stem2, exp);
    }

    private static void ComputeScaled(BigInteger ma, BigInteger mb, int s, out BigInteger q, out BigInteger r)
    {
        BigInteger num, den;
        if (s >= 0) { num = ma * Pow10(s); den = mb; }
        else { num = ma; den = mb * Pow10(-s); }
        q = BigInteger.DivRem(num, den, out r);
    }

        public override string ToString()
    {
        int len = CoeffLen;
        string digits = Mantissa.IsZero ? new string('0', len) : BigInteger.Abs(Mantissa).ToString();
        int e = Exponent;
        int adj = e + len - 1;
        string sign = Mantissa.Sign < 0 ? "-" : "";
        if (e <= 0 && adj >= -6)
        {
            if (e == 0) return sign + digits;
            int point = len + e;
            if (point > 0) return sign + digits.Substring(0, point) + "." + digits.Substring(point);
            return sign + "0." + new string('0', -point) + digits;
        }
        string mant = len > 1 ? digits[0] + "." + digits.Substring(1) : digits;
        return sign + mant + "E" + (adj >= 0 ? "+" : "") + adj.ToString(CultureInfo.InvariantCulture);
    }
}
