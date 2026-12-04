using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace LDrawImport.Tests
{
    public class UndoHistoryTests
    {
        readonly List<GameObject> _objects = new List<GameObject>();

        Brick NewBrick(string name)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            return go.AddComponent<Brick>();
        }

        [SetUp]
        public void SetUp() => UndoHistory.Clear();

        [TearDown]
        public void TearDown()
        {
            UndoHistory.Clear();
            foreach (GameObject go in _objects)
            {
                if (go != null)
                    Object.DestroyImmediate(go);
            }
            _objects.Clear();
        }

        [Test]
        public void TrashedStepSurvivesAnUnrelatedRemoval()
        {
            Brick root = NewBrick("root");
            Brick other = NewBrick("other");
            UndoHistory.Step step = UndoHistory.RecordMove(new[] { root });
            UndoHistory.MarkTrashed(step, root, new[] { root });
            root.gameObject.SetActive(false);

            UndoHistory.ForgetBricks(new[] { other });

            Assert.IsTrue(UndoHistory.CanUndo);
        }

        [Test]
        public void StepReferencingARemovedBrickIsDropped()
        {
            Brick brick = NewBrick("brick");
            UndoHistory.RecordMove(new[] { brick });

            UndoHistory.ForgetBricks(new[] { brick });

            Assert.IsFalse(UndoHistory.CanUndo);
        }

        [Test]
        public void TrashedStepIsDroppedWhenItsRootIsRemoved()
        {
            Brick root = NewBrick("root");
            UndoHistory.Step step = UndoHistory.RecordMove(new[] { root });
            UndoHistory.MarkTrashed(step, root, new[] { root });
            root.gameObject.SetActive(false);

            UndoHistory.ForgetBricks(new[] { root });

            Assert.IsFalse(UndoHistory.CanUndo);
        }

        [Test]
        public void UndoingFinishLeavesEveryBrickOnItsOwn()
        {
            Brick one = NewBrick("one");
            Brick two = NewBrick("two");
            Brick.BondTogether(new[] { one, two });
            UndoHistory.RecordUnbond(new[] { one, two }, "finishing the model");

            Assert.AreEqual("finishing the model", UndoHistory.Undo());
            Assert.IsNull(one.CurrentBond);
            Assert.IsNull(two.CurrentBond);
        }

        [Test]
        public void UndoingSeparateRestoresTheBond()
        {
            Brick one = NewBrick("one");
            Brick two = NewBrick("two");
            Brick.BondTogether(new[] { one, two });
            Brick.Bond bond = one.CurrentBond;
            UndoHistory.RecordMove(new[] { one, two }, "separating the model");
            one.LeaveBond();
            two.LeaveBond();

            Assert.AreEqual("separating the model", UndoHistory.Undo());
            Assert.AreSame(bond, one.CurrentBond);
            Assert.AreSame(bond, two.CurrentBond);
        }
    }
}
