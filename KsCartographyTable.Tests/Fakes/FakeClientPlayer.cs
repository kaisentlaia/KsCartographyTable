using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace KsCartographyTable.test.Unit;

public class FakeClientPlayer(string playerUID) : FakePlayer(playerUID), IClientPlayer
{
    public float CameraPitch { get; set; }

    public float CameraRoll { get; set; }

    public float CameraYaw { get; set; }

    public EnumCameraMode CameraMode => EnumCameraMode.FirstPerson;

    public void ShowChatNotification(string message)
    {
    }

    public void TriggerFpAnimation(EnumHandInteract anim)
    {
    }
}
