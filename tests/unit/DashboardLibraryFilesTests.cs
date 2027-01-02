using System;
using System.IO;
using System.Linq;
using Azom.Telemetry.Dashboard;

namespace UnitTests
{
    public static class DashboardLibraryFilesTests
    {
        private static void InTree(Action<string> body)
        {
            string root = Path.Combine(Path.GetTempPath(), "azom-lib-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { body(root); }
            finally { Directory.Delete(root, true); }
        }

        private static string Put(params string[] parts)
        {
            string file = Path.Combine(parts);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "{}");
            return file;
        }

        private static void Expect(string[] folders, string name, params string[] targets)
        {
            var got = DashboardLibraryFiles.DeleteTargets(folders, name);
            Assert.True(got.OrderBy(x => x).SequenceEqual(targets.OrderBy(x => x)), name + ": got " + string.Join(" | ", got));
        }

        public static void TestEveryCopyAndNoOtherDashboard() => InTree(root =>
        {
            string a = Path.Combine(root, "wheel"), b = Path.Combine(root, "studio");
            Put(a, "Core", "Core.mzdash"); Put(b, "Core", "core.mzdash");
            Put(b, "Core 2", "Core 2.mzdash"); Put(a, "Grids", "Grids.mzdash");
            Expect(new[] { a, b }, "Core", Path.Combine(a, "Core"), Path.Combine(b, "Core"));
            Expect(new[] { a, b }, "Missing");
            Expect(new[] { a, b }, "");
        });

        public static void TestSharedFoldersLoseOnlyTheFile() => InTree(root =>
        {
            string loose = Put(root, "Loose.mzdash");
            string renamed = Put(root, "stuff", "Mine.mzdash");
            string pair = Put(root, "Pair", "Pair.mzdash");
            Put(root, "Pair", "Pair v2.mzdash");
            Expect(new[] { root }, "Loose", loose);
            Expect(new[] { root }, "Mine", renamed);
            Expect(new[] { root }, "Pair", pair);
        });

        public static void TestLibraryFolderItselfIsNeverATarget() => InTree(root =>
        {
            // The custom folder can be the dashboard's own folder, or lie inside another one.
            string own = Path.Combine(root, "Solo");
            string file = Put(own, "Solo.mzdash");
            Expect(new[] { own }, "Solo", file);
            Expect(new[] { own + Path.DirectorySeparatorChar }, "Solo", file);
            string nested = Path.Combine(own, "sub");
            Directory.CreateDirectory(nested);
            Expect(new[] { root, nested }, "Solo", file);
        });
    }
}
