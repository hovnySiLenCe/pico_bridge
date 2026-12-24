using UnityEngine;

namespace PicoBridge.UI
{
    /// <summary>
    /// Whether each controller's ray rests on a panel button that must not drive teleop (the
    /// Fixed / Follow button, the Record button), and whether each hand's ray rests on any control of the panel. Set
    /// on the main thread by the panel controller, read when the tracking JSON is built
    /// ("uiHover" per controller and per hand).
    /// </summary>
    public static class UiHover
    {
        public enum Side { Unknown, Left, Right }

        public static volatile bool Left;
        public static volatile bool Right;
        public static volatile bool LeftHand;
        public static volatile bool RightHand;

        public static bool IsHovering(string side) => side == "left" ? Left : side == "right" && Right;

        /// <summary>The controller an interactor belongs to, from its rig object names
        /// ("Left Controller" / "Right Controller" in the scene's XR rig).</summary>
        public static Side SideOf(Transform transform)
        {
            for (var t = transform; t != null; t = t.parent)
            {
                string name = t.name.ToLowerInvariant();
                if (name.Contains("left"))
                    return Side.Left;
                if (name.Contains("right"))
                    return Side.Right;
            }
            return Side.Unknown;
        }
    }
}
