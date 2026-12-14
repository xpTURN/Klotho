using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Runtime.Serialization;
using Newtonsoft.Json;
using NUnit.Framework;
using xpTURN.Klotho.Deterministic.Math;
using xpTURN.Klotho.ECS;
using xpTURN.Klotho.ECS.Json;

namespace xpTURN.Klotho.Serialization.Tests
{
    public enum UnloadProbeKind { None, First, Second }

    [KlothoDataAsset(9310, AssetId = 9310)]
    public partial class UnloadProbeAsset : IDataAsset
    {
        [KlothoOrder(0)] public FP64 Speed;
        [KlothoOrder(1)] public FPVector2 Size;
        [KlothoOrder(2)] public FPVector3 Offset;
        [KlothoOrder(3)] public DataAssetRef Next;
        [KlothoOrder(4)] public int Cost;
    }

    public class UnloadProbeNested
    {
        public int A;
        public FP64 B;
        public UnloadProbeNested Child;
    }

    [TypeConverter(typeof(StringConverter))]
    public class UnloadProbeStringLike { public int A; }

    [JsonObject]
    public class UnloadProbeMarkedList : List<int> { }

    [Serializable]
    public class UnloadProbeSerializable : ISerializable
    {
        public void GetObjectData(SerializationInfo info, StreamingContext context) { }
    }

    /// <summary>JSON only: holds the member shapes the binary serializer does not take.</summary>
    public class UnloadProbeJsonAsset : IDataAsset
    {
        public UnloadProbeJsonAsset(int assetId) => AssetId = assetId;

        public int AssetId { get; }
        [KlothoOrder(0)] public UnloadProbeNested Nested;
        [KlothoOrder(1)] public List<UnloadProbeNested> Items;
        [KlothoOrder(2)] public Dictionary<string, UnloadProbeNested> Map;
        [KlothoOrder(3)] public UnloadProbeNested[] Array;
        [KlothoOrder(4)] public UnloadProbeKind? MaybeKind;
        [KlothoOrder(5)] public Dictionary<UnloadProbeKind, int> ByKind;
    }

    /// <summary>Called by reflection, in the default load context and in a collectible one.</summary>
    public static class UnloadProbe
    {
        public static string Nothing() => "";

        public static string EmptyArray() => Convert.ToHexString(DataAssetJsonConverter.ConvertMixedJsonToBytes("[]"));

        public static string MixedAssets()
        {
            string json = DataAssetJsonSerializer.SerializeMixedCollection(new List<IDataAsset>
            {
                new UnloadProbeAsset
                {
                    Speed = FP64.FromDouble(4.5),
                    Size = new FPVector2(FP64.One, FP64.FromDouble(0.25)),
                    Offset = new FPVector3(FP64.FromDouble(-1.25), FP64.Zero, FP64.FromDouble(2.5)),
                    Next = new DataAssetRef(77),
                    Cost = 13,
                },
            });
            return json + Convert.ToHexString(DataAssetJsonConverter.ConvertMixedJsonToBytes(json));
        }

        public static string JsonShapes()
        {
            var asset = new UnloadProbeJsonAsset(5)
            {
                Nested = new UnloadProbeNested { A = 1, B = FP64.One, Child = new UnloadProbeNested { A = 2 } },
                Items = new List<UnloadProbeNested> { new UnloadProbeNested { A = 3 } },
                Map = new Dictionary<string, UnloadProbeNested> { ["k"] = new UnloadProbeNested { A = 4 } },
                Array = new[] { new UnloadProbeNested { A = 5 } },
                MaybeKind = UnloadProbeKind.First,
                ByKind = new Dictionary<UnloadProbeKind, int> { [UnloadProbeKind.Second] = 6 },
            };
            return RoundTrip(asset);
        }

        public static string ContractKinds()
        {
            var resolver = new DataAssetContractResolver();
            var kinds = new List<string>();
            foreach (var type in new[]
            {
                typeof(UnloadProbeAsset), typeof(UnloadProbeNested), typeof(UnloadProbeKind), typeof(UnloadProbeKind?),
                typeof(FP64), typeof(FP64?), typeof(DataAssetRef), typeof(UnloadProbeNested[]), typeof(List<UnloadProbeNested>),
                typeof(Dictionary<string, UnloadProbeNested>), typeof(UnloadProbeStringLike), typeof(UnloadProbeMarkedList),
                typeof(UnloadProbeSerializable), typeof(Func<UnloadProbeNested>), typeof(string), typeof(Uri), typeof(Guid),
            })
                kinds.Add(type.Name + ":" + resolver.ResolveContract(type).GetType().Name);
            return string.Join("\n", kinds);
        }

        private static string RoundTrip<T>(T asset) where T : IDataAsset
        {
            string json = DataAssetJsonSerializer.Serialize(asset);
            string again = DataAssetJsonSerializer.Serialize(DataAssetJsonSerializer.Deserialize<T>(json));
            return json + "\n->\n" + again;
        }
    }

    /// <summary>
    /// The Godot editor loads the game's assemblies into a collectible load context and unloads it on every C#
    /// build. Reading DataAsset JSON must leave nothing behind that keeps that context alive.
    /// </summary>
    [TestFixture]
    public class DataAssetJsonUnloadTests
    {
        [TestCase(nameof(UnloadProbe.Nothing))]
        [TestCase(nameof(UnloadProbe.EmptyArray))]
        [TestCase(nameof(UnloadProbe.MixedAssets))]
        [TestCase(nameof(UnloadProbe.JsonShapes))]
        public void CollectibleContext_UnloadsAfterJson(string probe)
        {
            var context = RunAndUnload(probe, out _);

            for (int i = 0; i < 50 && context.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.IsFalse(context.IsAlive, "the load context is still alive after " + probe);
        }

        [TestCase(nameof(UnloadProbe.EmptyArray))]
        [TestCase(nameof(UnloadProbe.MixedAssets))]
        [TestCase(nameof(UnloadProbe.JsonShapes))]
        [TestCase(nameof(UnloadProbe.ContractKinds))]
        public void CollectibleContext_ReadsAndWritesTheSameAsTheDefaultContext(string probe)
        {
            string expected = (string)typeof(UnloadProbe).GetMethod(probe).Invoke(null, null);

            RunAndUnload(probe, out string actual);

            Assert.AreEqual(expected, actual);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference RunAndUnload(string probe, out string result)
        {
            string dir = Path.GetDirectoryName(typeof(DataAssetJsonUnloadTests).Assembly.Location);
            var context = new AssemblyLoadContext("klotho-unload-probe", isCollectible: true);
            context.Resolving += (c, name) =>
            {
                string path = Path.Combine(dir, name.Name + ".dll");
                return File.Exists(path) ? c.LoadFromAssemblyPath(path) : null;
            };

            // Resolving runs only after the default context has failed to supply an assembly, so the ones that must
            // be loaded a second time are loaded here.
            context.LoadFromAssemblyPath(Path.Combine(dir, "Newtonsoft.Json.dll"));
            context.LoadFromAssemblyPath(Path.Combine(dir, "xpTURN.Klotho.Runtime.dll"));
            Assembly tests = context.LoadFromAssemblyPath(Path.Combine(dir, "xpTURN.Klotho.Runtime.Tests.dll"));

            Type type = tests.GetType(typeof(UnloadProbe).FullName);
            Assert.IsTrue(type.IsCollectible);
            result = (string)type.GetMethod(probe).Invoke(null, null);

            context.Unload();
            return new WeakReference(context);
        }
    }
}
