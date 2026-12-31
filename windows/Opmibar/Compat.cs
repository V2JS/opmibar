using System;

namespace Opmibar
{
    // .NET Framework 4.8 没有 Math.Clamp，这里提供等价实现
    public static class Compat
    {
        public static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
        public static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
