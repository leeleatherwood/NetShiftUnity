using System.Collections;
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
using BATTLEOVERRIDE.NetShift.LLAPI.Prediction;
using BATTLEOVERRIDE.NetShift.Samples.QuickStart;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace BATTLEOVERRIDE.NetShift.Tests
{
    /// <summary>
    /// Tests the SHIPPED samples, not a copy of them: this assembly references
    /// BATTLEOVERRIDE.NetShift.Samples.QuickStart and drives the real
    /// <see cref="QuickStartCharacter"/>.
    ///
    /// Both samples are gated on compiling (verify_compile.sh) and QuickStart is gated on its size
    /// (quickstart_ratchet.sh). Neither of those says the code WORKS, and the claim being made about
    /// them - "server-authoritative movement with client-side prediction in under 100 lines" - is a
    /// claim about behaviour. A sample that compiles at the right length and mispredicts is worse
    /// than no sample, because it is the first thing a new user copies.
    ///
    /// What makes prediction correct is not the netcode, which is tested elsewhere; it is that the
    /// game's three overrides hold up their end of a contract:
    ///   1. ExecuteInput is deterministic given (state, input) - the same input from the same state
    ///      produces the same result, or replay diverges from the server.
    ///   2. RestoreState is the exact inverse of CaptureState - rollback rewinds THROUGH it, so
    ///      anything CaptureState misses is silently not rewound.
    ///   3. NeedsReconciliation actually discriminates - one that always returns false never
    ///      corrects, and one that always returns true replays every tick forever.
    /// Those are what this asserts.
    /// </summary>
    public class SampleContractTests
    {
        private GameObject _go;

        [SetUp]
        public void Setup()
        {
            // NetShiftEntity first: NetShiftPredictedBehaviour.Awake resolves Identity from it, and
            // AddComponent runs Awake synchronously, so the reverse order leaves Identity null.
            _go = new GameObject("QuickStartCharacter");
            _go.AddComponent<CharacterController>();
            _go.AddComponent<NetShiftEntity>();
            _go.AddComponent<QuickStartCharacter>();
        }

        [TearDown]
        public void Teardown()
        {
            if (_go != null) Object.DestroyImmediate(_go);
        }

        private QuickStartCharacter Character => _go.GetComponent<QuickStartCharacter>();

        private static NetShiftCharacterInput Forward(float amount = 1f)
        {
            var input = new NetShiftCharacterInput { Move = new Vector2(0f, amount) };
            return input;
        }

        [UnityTest]
        public IEnumerator ExecuteInput_MovesTheCharacter()
        {
            var character = Character;
            yield return null; // let Awake/Start settle so CharacterController is usable

            Vector3 before = _go.transform.position;
            character.ExecuteInput(Forward(), isResimulation: false);
            Vector3 after = _go.transform.position;

            Assert.Greater(after.z, before.z + 0.001f,
                "Forward input must move the character forward. A sample whose ExecuteInput does " +
                "nothing would still compile, still be 77 lines, and still pass every other gate.");
        }

        [UnityTest]
        public IEnumerator ExecuteInput_IsDeterministic_WhichIsWhatMakesReplayAgree()
        {
            var character = Character;
            yield return null;

            var start = character.CaptureState();

            character.ExecuteInput(Forward(), false);
            var firstRun = character.CaptureState();

            // Rewind and run the identical input again. Replay does exactly this, many times per
            // correction; if the two disagree the client drifts from the server every time it
            // reconciles, which presents as rubber-banding that no amount of netcode tuning fixes.
            character.RestoreState(start);
            Physics.SyncTransforms();
            character.ExecuteInput(Forward(), true);
            var secondRun = character.CaptureState();

            Assert.AreEqual(firstRun.Position.x, secondRun.Position.x, 1e-4f, "Replay diverged in X.");
            Assert.AreEqual(firstRun.Position.y, secondRun.Position.y, 1e-4f, "Replay diverged in Y.");
            Assert.AreEqual(firstRun.Position.z, secondRun.Position.z, 1e-4f, "Replay diverged in Z.");
        }

        [UnityTest]
        public IEnumerator RestoreState_IsTheInverseOfCaptureState()
        {
            var character = Character;
            yield return null;

            // Get the character into a non-default state rather than testing the identity case,
            // which any implementation passes.
            character.ExecuteInput(Forward(), false);
            var captured = character.CaptureState();

            character.ExecuteInput(Forward(), false);
            Assert.AreNotEqual(captured.Position, character.CaptureState().Position,
                "Precondition: the character actually moved away from the captured state.");

            character.RestoreState(captured);
            Physics.SyncTransforms();
            var restored = character.CaptureState();

            Assert.AreEqual(captured.Position.x, restored.Position.x, 1e-4f);
            Assert.AreEqual(captured.Position.y, restored.Position.y, 1e-4f);
            Assert.AreEqual(captured.Position.z, restored.Position.z, 1e-4f);
            Assert.AreEqual(captured.Velocity.y, restored.Velocity.y, 1e-4f,
                "Vertical speed is carried in state precisely because it is not derivable from the " +
                "transform; a rollback that drops it makes the character fall at the wrong rate " +
                "after every correction.");
        }

        [UnityTest]
        public IEnumerator NeedsReconciliation_DiscriminatesRatherThanAlwaysAgreeing()
        {
            var character = Character;
            yield return null;

            var server = character.CaptureState();

            var identical = server;
            Assert.IsFalse(character.NeedsReconciliation(identical, server),
                "An exact match must not trigger a rollback, or the client replays every tick.");

            var diverged = server;
            diverged.Position = server.Position + new Vector3(0f, 0f, 5f);
            Assert.IsTrue(character.NeedsReconciliation(diverged, server),
                "A five-metre disagreement must trigger a rollback. A NeedsReconciliation that " +
                "never fires is the failure mode that looks perfect in a LAN test and desyncs on " +
                "a real connection.");
        }

        /// <summary>
        /// The default input type is only useful if the buttons survive the trip. This is the
        /// bitmask helper contract, which the sample relies on to read a jump.
        /// </summary>
        [Test]
        public void DefaultInput_ButtonMaskRoundTrips()
        {
            var input = new NetShiftCharacterInput();

            Assert.IsFalse(input.Held(NetShiftButtons.Jump));

            input.Set(NetShiftButtons.Jump, true);
            input.Set(NetShiftButtons.Sprint, true);
            Assert.IsTrue(input.Held(NetShiftButtons.Jump));
            Assert.IsTrue(input.Held(NetShiftButtons.Jump | NetShiftButtons.Sprint), "Held requires ALL bits.");
            Assert.IsTrue(input.HeldAny(NetShiftButtons.Jump | NetShiftButtons.Fire), "HeldAny requires ANY bit.");
            Assert.IsFalse(input.Held(NetShiftButtons.Jump | NetShiftButtons.Fire), "Fire was never set.");

            input.Set(NetShiftButtons.Jump, false);
            Assert.IsFalse(input.Held(NetShiftButtons.Jump), "Clearing one flag must not clear the others.");
            Assert.IsTrue(input.Held(NetShiftButtons.Sprint));
        }

        /// <summary>
        /// The default state must expose a position and rotation to be rewindable, or hit
        /// validation silently skips every entity using it - the whole point of shipping a default.
        /// </summary>
        [Test]
        public void DefaultState_IsRewindable()
        {
            var state = new NetShiftCharacterState
            {
                Position = new Vector3(1f, 2f, 3f),
                Rotation = Quaternion.Euler(0f, 90f, 0f),
            };

            Assert.IsInstanceOf<INetShiftTransformState>(state,
                "Lag compensation reads historical transforms through INetShiftTransformState; a " +
                "state that does not implement it cannot be rewound.");

            var asTransform = (INetShiftTransformState)state;
            Assert.AreEqual(new Vector3(1f, 2f, 3f), asTransform.Position);
            Assert.AreEqual(90f, asTransform.Rotation.eulerAngles.y, 1e-3f);
        }
    }
}
