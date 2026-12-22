using System;
using System.Collections.Generic;

namespace DocStamp.Core
{
        public static class TableMergePlanner
    {
                public static IReadOnlyList<TableMergeRange> Plan(IReadOnlyList<TableMergeRange>? merges, int rowCount, int colCount)
        {
            var result = new List<TableMergeRange>();
            if (merges == null || rowCount <= 0 || colCount <= 0)
            {
                return result;
            }

            var taken = new bool[rowCount, colCount];
            foreach (TableMergeRange m in merges)
            {
                int r0 = Math.Max(0, m.StartRow);
                int c0 = Math.Max(0, m.StartCol);
                int r1 = Math.Min(rowCount - 1, m.EndRow);
                int c1 = Math.Min(colCount - 1, m.EndCol);
                if (r0 > r1 || c0 > c1 || (r0 == r1 && c0 == c1))
                {
                    continue;
                }

                if (Overlaps(taken, r0, c0, r1, c1))
                {
                    continue;
                }

                for (int r = r0; r <= r1; r++)
                {
                    for (int c = c0; c <= c1; c++)
                    {
                        taken[r, c] = true;
                    }
                }

                result.Add(new TableMergeRange(r0, c0, r1, c1));
            }

            return result;
        }

                public static bool[,] CoveredMask(IReadOnlyList<TableMergeRange> planned, int rowCount, int colCount)
        {
            var covered = new bool[Math.Max(0, rowCount), Math.Max(0, colCount)];
            foreach (TableMergeRange m in planned)
            {
                for (int r = m.StartRow; r <= m.EndRow; r++)
                {
                    for (int c = m.StartCol; c <= m.EndCol; c++)
                    {
                        covered[r, c] = !(r == m.StartRow && c == m.StartCol);
                    }
                }
            }

            return covered;
        }

        private static bool Overlaps(bool[,] taken, int r0, int c0, int r1, int c1)
        {
            for (int r = r0; r <= r1; r++)
            {
                for (int c = c0; c <= c1; c++)
                {
                    if (taken[r, c])
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
