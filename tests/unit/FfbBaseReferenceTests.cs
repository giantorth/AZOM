using Azom.Settings;

namespace UnitTests
{
    public static class FfbBaseReferenceTests
    {
        private static FfbBaseReference Base(string model, string code, double nm)
            => new FfbBaseReference { Model = model, HardwareCode = code, RatedNm = nm };

        public static void TestNewModelOffersRescale()
        {
            var r9 = Base("R9", "", 9);
            var r21 = Base("R21", "D11", 21);
            Assert.True(r9.NeedsRescaleFor(r21), "R9 -> R21 asks");
            Assert.True(!r9.ShouldFollow(r21), "not recorded before the answer");
            Assert.Equal(43, FfbBaseReference.Rescale(100, r9.MultiplierTo(r21), 0, 200), "R9 100 % on an R21");
            Assert.Equal(100, FfbBaseReference.Rescale(43, r21.MultiplierTo(r9), 0, 200), "and back");
            Assert.Equal(200, FfbBaseReference.Rescale(100, r21.MultiplierTo(r9), 0, 200), "capped");
        }

        public static void TestVariantsSharingAName()
        {
            var r5 = Base("R5", "D05", 5.5);
            Assert.True(r5.NeedsRescaleFor(Base("R5", "D13", 6)), "R5 -> R5 Pro asks");
            var pro = Base("R5", "D13", 6);
            var unread = Base("R5", "", 5.5);
            Assert.True(!pro.NeedsRescaleFor(unread) && !pro.ShouldFollow(unread), "unread code changes nothing");
            Assert.True(unread.ShouldFollow(pro), "code learned later is recorded");
        }

        public static void TestSilentUpdates()
        {
            var r16 = Base("R16", "D12", 16);
            Assert.True(!r16.ShouldFollow(Base("R16", "D12", 16)), "same base");
            Assert.True(r16.ShouldFollow(Base("R16", "D12", 18)), "torque boost unlocked");
            Assert.True(!r16.NeedsRescaleFor(Base("R16", "D12", 18)), "boost doesn't ask");
            var r16s = Base("R16S", "D12", 16);
            Assert.True(!r16.NeedsRescaleFor(r16s) && r16.ShouldFollow(r16s), "equal torque doesn't ask");
        }
    }
}
