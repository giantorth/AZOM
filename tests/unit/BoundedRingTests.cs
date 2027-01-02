using System.Linq;
using Azom.Diagnostics;

namespace UnitTests
{
    public static class BoundedRingTests
    {
        public static void TestFillWrapAndCopies()
        {
            var r = new BoundedRing<int>(4);
            Assert.Equal(0, r.ToArray().Length, "empty");
            r.Add(1); r.Add(2);
            Assert.Equal("1,2", string.Join(",", r.ToArray()), "partial");
            Assert.Equal("0,0,0,1,2", string.Join(",", r.ToRightAligned(5)), "right-aligned partial");
            for (int i = 3; i <= 7; i++) r.Add(i);
            Assert.Equal(4, r.Count, "saturates");
            Assert.Equal("4,5,6,7", string.Join(",", r.ToArray()), "wrapped, oldest first");
            Assert.Equal("6,7", string.Join(",", r.ToRightAligned(2)), "newest two");
            Assert.Equal("0,4,5,6,7", string.Join(",", r.ToRightAligned(5)), "longer than capacity");
            var dst = new int[3];
            Assert.Equal(3, r.CopyNewestTo(dst, 0, 3), "copied");
            Assert.Equal("5,6,7", string.Join(",", dst), "copy newest");
            r.Clear();
            Assert.Equal(0, r.Count, "cleared");
            r.Add(9);
            Assert.Equal("9", string.Join(",", r.ToArray()), "after clear");
        }

        public static void TestMatchesLinkedListCap()
        {
            var r = new BoundedRing<int>(5);
            var list = new System.Collections.Generic.LinkedList<int>();
            for (int i = 0; i < 23; i++)
            {
                r.Add(i);
                list.AddLast(i);
                while (list.Count > 5) list.RemoveFirst();
                Assert.Equal(string.Join(",", list), string.Join(",", r.ToArray()), $"step {i}");
            }
        }
    }
}
