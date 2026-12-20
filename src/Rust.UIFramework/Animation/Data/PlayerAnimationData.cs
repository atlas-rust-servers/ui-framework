using System.Collections.Generic;
using Network;
using Oxide.Ext.UiFramework.Libraries;
using Oxide.Ext.UiFramework.Pooling;

namespace Oxide.Ext.UiFramework.Animation;

internal sealed class PlayerAnimationData : BasePoolable
{
    public ulong PlayerId;
    public SendInfo Send;
    public int Index;
    public readonly List<AnimationId> Animations = [];

    public static PlayerAnimationData Create(ISendableAnimation animation, ulong playerId) => UiPool.Internal.Get<PlayerAnimationData>().Init(animation.Send, playerId);
    
    private PlayerAnimationData Init(SendInfo send, ulong playerId)
    {
        PlayerId = playerId;   
        Send = send;
        return this;
    }

    protected override void EnterPool()
    {
        Index = -1;
        PlayerId = 0;
        Send = default;
        Animations.Clear();
        base.EnterPool();
    }
}