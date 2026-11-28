using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using NUnit.Framework;

using xpTURN.Klotho.ECS.FSM;

namespace xpTURN.Klotho.ECS.Tests
{
    /// <summary>
    /// MED-6 — HFSMRoot static registry: Register / Has / Get / Clear behavior and the
    /// idempotent-throw duplicate-registration policy (Q1=(b)).
    /// </summary>
    [TestFixture]
    public class HFSMRegistryTests
    {
        private const int RootId = 9501;

        private static HFSMRoot MakeRoot(int rootId) => new HFSMRoot
        {
            RootId         = rootId,
            DefaultStateId = 0,
            States         = new HFSMStateNode[1],
        };

        [SetUp]
        public void SetUp() => HFSMRoot.Clear();

        [TearDown]
        public void TearDown() => HFSMRoot.Clear();

        [Test]
        public void Register_ThenHasAndGet()
        {
            var root = MakeRoot(RootId);
            HFSMRoot.Register(root);

            Assert.IsTrue(HFSMRoot.Has(RootId));
            Assert.AreSame(root, HFSMRoot.Get(RootId));
        }

        [Test]
        public void Clear_RemovesEntries()
        {
            HFSMRoot.Register(MakeRoot(RootId));
            HFSMRoot.Clear();

            Assert.IsFalse(HFSMRoot.Has(RootId));
            Assert.Throws<ArgumentException>(() => HFSMRoot.Get(RootId));
        }

        [Test]
        public void Get_Unknown_Throws()
        {
            Assert.Throws<ArgumentException>(() => HFSMRoot.Get(RootId));
        }

        [Test]
        public void Register_SameInstanceTwice_IsNoOp()
        {
            var root = MakeRoot(RootId);
            HFSMRoot.Register(root);

            Assert.DoesNotThrow(() => HFSMRoot.Register(root));
            Assert.AreSame(root, HFSMRoot.Get(RootId));
        }

        [Test]
        public void Register_DifferentInstanceSameId_Throws()
        {
            HFSMRoot.Register(MakeRoot(RootId));

            Assert.Throws<InvalidOperationException>(() => HFSMRoot.Register(MakeRoot(RootId)));
        }

        private static FieldInfo RegistryField
            => typeof(HFSMRoot).GetField("_registry", BindingFlags.NonPublic | BindingFlags.Static);

        [Test] // A reader that already holds the registry keeps a complete one while another thread registers or clears.
        public void RegisterAndClear_LeaveTheRegistryAReaderHolds_Unchanged()
        {
            HFSMRoot.Register(MakeRoot(RootId));
            var held = (Dictionary<int, HFSMRoot>)RegistryField.GetValue(null);

            HFSMRoot.Register(MakeRoot(RootId + 1));
            Assert.AreEqual(1, held.Count, "registering must not change the registry a reader already holds");
            Assert.IsFalse(held.ContainsKey(RootId + 1));
            Assert.IsTrue(HFSMRoot.Has(RootId + 1));

            var heldBeforeClear = (Dictionary<int, HFSMRoot>)RegistryField.GetValue(null);
            HFSMRoot.Clear();
            Assert.AreEqual(2, heldBeforeClear.Count, "clearing must not empty the registry a reader already holds");
            Assert.IsFalse(HFSMRoot.Has(RootId));
        }

        [Test] // Readers on other threads keep finding a registered root while more roots are registered.
        public void Get_FromOtherThreads_WhileRegistering_AlwaysFindsARegisteredRoot()
        {
            const int Rounds = 200, Writes = 2000, Readers = 4;
            long failures = 0;
            int missingAfter = 0;
            for (int round = 0; round < Rounds; round++)
            {
                HFSMRoot.Clear();
                HFSMRoot.Register(MakeRoot(RootId));
                int stop = 0;
                var readers = new Thread[Readers];
                for (int t = 0; t < Readers; t++)
                {
                    readers[t] = new Thread(() =>
                    {
                        while (Volatile.Read(ref stop) == 0)
                        {
                            try
                            {
                                if (!HFSMRoot.Has(RootId) || HFSMRoot.Get(RootId).RootId != RootId)
                                    Interlocked.Increment(ref failures);
                            }
                            catch (ArgumentException) { Interlocked.Increment(ref failures); }
                        }
                    });
                    readers[t].Start();
                }
                for (int i = 0; i < Writes; i++)
                    HFSMRoot.Register(MakeRoot(RootId + 1 + i));
                Volatile.Write(ref stop, 1);
                foreach (var reader in readers) reader.Join();
                for (int i = 0; i < Writes; i++)
                    if (!HFSMRoot.Has(RootId + 1 + i)) missingAfter++;
            }
            Assert.AreEqual(0, failures, "a reader failed to find a root registered before it started");
            Assert.AreEqual(0, missingAfter, "a registered root is missing after the writer finished");
        }

        [Test] // The editor's HFSM window reads this field by name and casts it to this type; a rename or a type
               // change breaks the window without a compile error.
        public void RegistryField_KeepsTheNameAndTypeTheEditorWindowReads()
        {
            var field = RegistryField;
            Assert.IsNotNull(field);
            Assert.AreEqual(typeof(Dictionary<int, HFSMRoot>), field.FieldType);

            var root = MakeRoot(RootId);
            HFSMRoot.Register(root);
            Assert.AreSame(root, ((Dictionary<int, HFSMRoot>)field.GetValue(null))[RootId]);
        }

        [Test]
        public void BuildIsolated_RootsRunSideBySide_WithoutTheRegistry()
        {
            var rootA = new HFSMBuilder(RootId)
                .Default(0)
                .State(0).To(1, new ConstDecision(true), priority: 1)
                .State(1)
                .BuildIsolated(strict: true);
            var rootB = new HFSMBuilder(RootId)
                .Default(0)
                .State(0)
                .BuildIsolated(strict: true);

            Assert.IsFalse(HFSMRoot.Has(RootId));
            Assert.AreNotSame(rootA, rootB);

            var frame = new Frame(16, null);
            var a = frame.CreateEntity();
            var b = frame.CreateEntity();
            HFSMManager.Init(ref frame, a, rootA);
            HFSMManager.Init(ref frame, b, rootB);
            Assert.AreEqual(0, HFSMManager.GetLeafStateId(ref frame, a));
            Assert.AreEqual(0, HFSMManager.GetLeafStateId(ref frame, b));

            HFSMManager.Update(ref frame, a, rootA);
            HFSMManager.Update(ref frame, b, rootB);
            Assert.AreEqual(1, HFSMManager.GetLeafStateId(ref frame, a));
            Assert.AreEqual(0, HFSMManager.GetLeafStateId(ref frame, b));

            HFSMManager.Deinit(ref frame, a, rootA);
            HFSMManager.Deinit(ref frame, b, rootB);
            Assert.AreEqual(-1, HFSMManager.GetLeafStateId(ref frame, a));
            Assert.AreEqual(-1, HFSMManager.GetLeafStateId(ref frame, b));
            Assert.IsFalse(HFSMRoot.Has(RootId));
        }

        [Test]
        public void ExplicitRoot_OfAnotherId_IsRejected()
        {
            var rootA = new HFSMBuilder(RootId).Default(0).State(0).BuildIsolated();
            var rootB = new HFSMBuilder(RootId + 1).Default(0).State(0).BuildIsolated();

            var frame = new Frame(16, null);
            var e = frame.CreateEntity();
            HFSMManager.Init(ref frame, e, rootA);

            Assert.Throws<InvalidOperationException>(() => HFSMManager.Update(ref frame, e, rootB));
            Assert.Throws<InvalidOperationException>(() => HFSMManager.Deinit(ref frame, e, rootB));
            Assert.AreEqual(0, HFSMManager.GetLeafStateId(ref frame, e), "the rejected calls left the FSM as it was");

            Assert.DoesNotThrow(() => HFSMManager.Update(ref frame, e, rootA));
            HFSMManager.Deinit(ref frame, e, rootA);
            Assert.AreEqual(-1, HFSMManager.GetLeafStateId(ref frame, e));
        }
    }
}
