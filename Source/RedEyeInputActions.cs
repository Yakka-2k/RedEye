using LethalCompanyInputUtils.Api;
using UnityEngine.InputSystem;

namespace RedEye
{
    public class RedEyeInputActions : LcInputActions
    {
        [InputAction("<Keyboard>/period", Name = "Toggle RedEye")]
        public InputAction ToggleKey { get; set; }
    }
}
