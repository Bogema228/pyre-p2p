using GSGE;
using GSGE.Code.GUI;
using GSGE.Code.GUI.Input;
using GSGE.Code.Players;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using PyreP2P.Mod.Lockstep;
using PyreP2P.Mod.Net;

namespace PyreP2P.Mod.Patches
{
    /// <summary>
    /// Intercepts GSGE.Code.Players.PlayerManager.HandleInput(float) during active lockstep
    /// to inject deterministic local + remote TickInputs into Player 1 (Team A) and Player 2 (Team B),
    /// covering both live Rite gameplay controls and Versus setup / RosterScreen draft cursor+clicks.
    /// Verified in ref/EngineDecompiled/GSGE.Code.Players/PlayerManager.cs:109-271
    /// and ref/EngineDecompiled/GSGE.Code.GUI.Input/InputHandler.cs, MouseHandler.cs, GamePadHandler.cs.
    /// </summary>
    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.HandleInput), new[] { typeof(float) })]
    internal static class LockstepInputPatch
    {
        private static readonly AccessTools.FieldRef<InputHandler, MouseHandler> MouseHandlerRef =
            AccessTools.FieldRefAccess<InputHandler, MouseHandler>("_mouseHandler");

        private static readonly AccessTools.FieldRef<InputHandler, GamePadHandler> GamePadHandlerRef =
            AccessTools.FieldRefAccess<InputHandler, GamePadHandler>("_gamePadHandler");

        private static readonly AccessTools.FieldRef<MouseHandler, MouseState> MousePrevRef =
            AccessTools.FieldRefAccess<MouseHandler, MouseState>("_previousState");

        private static readonly AccessTools.FieldRef<MouseHandler, MouseState> MouseCurrRef =
            AccessTools.FieldRefAccess<MouseHandler, MouseState>("_currentState");

        private static readonly AccessTools.FieldRef<GamePadHandler, GamePadState> PadPrevRef =
            AccessTools.FieldRefAccess<GamePadHandler, GamePadState>("_previousState");

        private static readonly AccessTools.FieldRef<GamePadHandler, GamePadState> PadCurrRef =
            AccessTools.FieldRefAccess<GamePadHandler, GamePadState>("_currentState");

        private static bool Prefix(float elapsedSeconds)
        {
            LockstepSession session = LockstepSession.Instance;
            if (session == null || !session.IsSimulationActive || session.IsPeerDisconnected)
            {
                return true;
            }

            ScreenManager sm = App.GetScreenManager();
            if (session.IsLoadingMap || (sm != null && sm.HasScreen(typeof(LoadScreen))) || World.IsBeginRequested)
            {
                return true;
            }

            bool onMenuScreen = sm != null && sm.HasNonGameplayScreen();

            World.resetStep();

            EnsurePlayerAndHandler(0, ControllerIndex.One);
            EnsurePlayerAndHandler(1, ControllerIndex.Two);

            ApplyTickInput(
                PlayerManager.Inputs[(int)ControllerIndex.One],
                session.CurrentP1Input,
                session.PreviousP1Input,
                onMenuScreen);

            ApplyTickInput(
                PlayerManager.Inputs[(int)ControllerIndex.Two],
                session.CurrentP2Input,
                session.PreviousP2Input,
                onMenuScreen);

            for (int i = 0; i < PlayerManager.Players.Length; i++)
            {
                Player player = PlayerManager.Players[i];
                if (player == null || player.ControllerIndex == ControllerIndex.None)
                {
                    continue;
                }

                InputHandler handler = PlayerManager.Inputs[(int)player.ControllerIndex];
                if (handler == null)
                {
                    continue;
                }

                handler.DoFx = true;
                handler.IsPrediction = false;
                player.HandleInput(elapsedSeconds, handler);
                ScriptManager.HandleInput(handler, player);
            }

            return false;
        }

        private static void EnsurePlayerAndHandler(int playerIndex, ControllerIndex controllerIndex)
        {
            Player player = PlayerManager.Players[playerIndex];
            if (player == null)
            {
                player = PlayerManager.AddPlayer(playerIndex);
            }

            if (player.ControllerIndex != controllerIndex)
            {
                player.ControllerIndex = controllerIndex;
            }

            if (PlayerManager.Inputs[(int)controllerIndex] == null)
            {
                PlayerManager.Inputs[(int)controllerIndex] = new InputHandler(controllerIndex);
            }
        }

        private static void ApplyTickInput(InputHandler handler, TickInput curr, TickInput prev, bool onMenuScreen)
        {
            if (handler == null)
            {
                return;
            }

            uint currMask = curr.InputMask;
            uint prevMask = prev.InputMask;

            RemappableControlState[] states = handler.State;
            for (int i = 0; i < states.Length; i++)
            {
                states[i] = RemappableControlState.None;
            }

            SetControlBit(states, Controls.Up, currMask, prevMask, InputBits.Up);
            SetControlBit(states, Controls.Down, currMask, prevMask, InputBits.Down);
            SetControlBit(states, Controls.Left, currMask, prevMask, InputBits.Left);
            SetControlBit(states, Controls.Right, currMask, prevMask, InputBits.Right);
            SetControlBit(states, Controls.Cast, currMask, prevMask, InputBits.Cast);
            SetControlBit(states, Controls.Jump, currMask, prevMask, InputBits.Jump);
            SetControlBit(states, Controls.Sprint, currMask, prevMask, InputBits.Sprint);
            SetControlBit(states, Controls.Pass, currMask, prevMask, InputBits.Pass);
            SetControlBit(states, Controls.CycleLeft, currMask, prevMask, InputBits.CycleLeft);
            SetControlBit(states, Controls.CycleRight, currMask, prevMask, InputBits.CycleRight);
            SetControlBit(states, Controls.Taunt, currMask, prevMask, InputBits.Taunt);
            SetControlBit(states, Controls.Use, currMask, prevMask, InputBits.Use);
            SetControlBit(states, Controls.AutoLock, currMask, prevMask, InputBits.AutoLock);
            SetControlBit(states, Controls.Stop, currMask, prevMask, InputBits.Stop);
            SetControlBit(states, Controls.GuideBookLeft, currMask, prevMask, InputBits.GuideBookLeft);
            SetControlBit(states, Controls.GuideBookRight, currMask, prevMask, InputBits.GuideBookRight);
            SetControlBit(states, Controls.Confirm, currMask, prevMask, InputBits.Confirm);
            SetControlBit(states, Controls.Cancel, currMask, prevMask, InputBits.Cancel);

            handler.LeftStickLocation = new Vector2(curr.AxisXFloat, curr.AxisYFloat);
            handler.UsingDirectControl = true;
            handler.UsingMouse = onMenuScreen;
            handler.ForceSelectPressFrames = 0;

            if (onMenuScreen)
            {
                Vector2 currVirtual = new Vector2(curr.CursorX, curr.CursorY);
                Vector2 prevVirtual = new Vector2(prev.CursorX, prev.CursorY);

                if (handler.Cursor != null)
                {
                    handler.Cursor.Location = currVirtual;
                }

                // Synthesize MouseHandler state from lockstepped virtual cursor + Select/AltSelect
                MouseHandler mh = MouseHandlerRef(handler);
                if (mh != null)
                {
                    Point currScreen = Resolution.VirtualToScreenCoordinates(currVirtual);
                    Point prevScreen = Resolution.VirtualToScreenCoordinates(prevVirtual);

                    bool currLeft = (currMask & (uint)InputBits.Select) != 0;
                    bool currRight = (currMask & (uint)InputBits.AltSelect) != 0;
                    bool prevLeft = (prevMask & (uint)InputBits.Select) != 0;
                    bool prevRight = (prevMask & (uint)InputBits.AltSelect) != 0;

                    MousePrevRef(mh) = new MouseState(prevScreen.X, prevScreen.Y, 0, prevLeft, prevRight, false);
                    MouseCurrRef(mh) = new MouseState(currScreen.X, currScreen.Y, 0, currLeft, currRight, false);
                }

                // Synthesize GamePadHandler state so menu navigation & ControllerIndex.Two shortcuts work identically
                GamePadHandler gph = GamePadHandlerRef(handler);
                if (gph != null)
                {
                    PadPrevRef(gph) = BuildSyntheticPadState(prev);
                    PadCurrRef(gph) = BuildSyntheticPadState(curr);
                }
            }
            else
            {
                if (handler.Cursor != null)
                {
                    handler.Cursor.Location = Vector2.Zero;
                }
            }
        }

        private static GamePadState BuildSyntheticPadState(TickInput input)
        {
            uint m = input.InputMask;
            Buttons btns = 0;
            if ((m & (uint)InputBits.Cancel) != 0) btns |= Buttons.B;
            if ((m & (uint)InputBits.Up) != 0) btns |= Buttons.DPadUp;
            if ((m & (uint)InputBits.Down) != 0) btns |= Buttons.DPadDown;
            if ((m & (uint)InputBits.Left) != 0) btns |= Buttons.DPadLeft;
            if ((m & (uint)InputBits.Right) != 0) btns |= Buttons.DPadRight;

            // Note: do NOT mirror InputBits.Select onto Buttons.A here if mouse LeftButton is already synthesized,
            // otherwise MenuScreen.HandleInput could double-trigger both mouse click and gamepad A in the same tick.
            // ControllerIndex.Two on LocalMPScreen uses WasSelectPressed() which checks Mouse LeftButton as well!
            var sticks = new GamePadThumbSticks(new Vector2(input.AxisXFloat, input.AxisYFloat), Vector2.Zero);
            var triggers = new GamePadTriggers(0f, 0f);
            var buttons = new GamePadButtons(btns);
            var dpad = new GamePadDPad(btns);
            return new GamePadState(sticks, triggers, buttons, dpad);
        }

        private static void SetControlBit(
            RemappableControlState[] states,
            RemappableControl control,
            uint currMask,
            uint prevMask,
            InputBits bit)
        {
            if (control == null || !control.Enabled)
            {
                return;
            }

            int idx = control.Index;
            if (idx < 0 || idx >= states.Length)
            {
                return;
            }

            uint b = (uint)bit;
            bool downNow = (currMask & b) != 0;
            bool downPrev = (prevMask & b) != 0;

            RemappableControlState s = RemappableControlState.None;
            if (downNow) s |= RemappableControlState.IsDown;
            if (downNow && !downPrev) s |= RemappableControlState.WasPressed;
            if (!downNow && downPrev) s |= RemappableControlState.WasReleased;
            states[idx] = s;
        }
    }
}
