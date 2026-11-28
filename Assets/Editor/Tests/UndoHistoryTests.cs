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
    }
}
