using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Network;
using Oxide.Ext.UiFramework.Exceptions;
using Oxide.Ext.UiFramework.Extensions;
using Oxide.Ext.UiFramework.Logging;
using Oxide.Ext.UiFramework.Plugins;
using Oxide.Ext.UiFramework.Pooling;
using Oxide.Ext.UiFramework.Types;

namespace Oxide.Ext.UiFramework.Animation;

internal class AnimationData : ISingleton
{
    private readonly ConcurrentDictionary<AnimationId, IAnimation> _allAnimations = new();
    private readonly ConcurrentDictionary<AnimationId, ISendableAnimation> _groupAnimations = new();
    // Publish and retire a player and both indexes together. Only IDs and SendInfo escape the lock.
    private readonly object _playerLock = new();
    private bool _processingFrame;
    private readonly List<(AnimationId Id, IAnimation Animation)> _pendingDisposals = [];
    private readonly List<PlayerAnimationData> _activePlayers = [];
    private readonly Dictionary<AnimationId, PlayerAnimationData> _animationPlayer = new();
    private readonly Dictionary<ulong, PlayerAnimationData> _playerAnimations = new();
    private readonly IUiLogger _logger = Singleton<UiLoggerFactory>.Instance.CreateExtensionLogger<AnimationData>();

    internal ConcurrentDictionary<AnimationId, ISendableAnimation> GroupAnimations => _groupAnimations;
    
    public int Count => _allAnimations.Count;

    private AnimationData() { }
    
    public IAnimation GetAnimation(AnimationId id) => _allAnimations.GetValueOrDefault(id);
    public bool TryGetAnimation(AnimationId id, out IAnimation animation) => _allAnimations.TryGetValue(id, out animation);
    
    public ISendableAnimation GetSendableAnimation(AnimationId id) => _allAnimations.GetValueOrDefault(id) as ISendableAnimation;
    public bool TryGetSendableAnimation(AnimationId id, out ISendableAnimation sendable)
    {
        if (_allAnimations.TryGetValue(id, out IAnimation animation) && animation is ISendableAnimation send)
        {
            sendable = send;
            return true;
        }

        sendable = default;
        return false;
    }

    public void AddAnimation(IAnimation animation)
    {
        _allAnimations[animation.Id] = animation;
    }
    
    public void OnAnimationQueued(AnimationId id, ISendableAnimation animation)
    {
        lock (_playerLock)
        {
            // Cancellation or unload may have won the race with the send thread.
            if (!_allAnimations.TryGetValue(id, out IAnimation current) || current != animation || animation.Id != id)
                return;

            AnimationException.ThrowIfMissingSend(animation);
            if (!animation.TryGetSinglePlayer(out ulong playerId))
            {
                _groupAnimations[id] = animation;
                return;
            }

            if (_animationPlayer.ContainsKey(id))
                return;

            if (!_playerAnimations.TryGetValue(playerId, out PlayerAnimationData player))
            {
                player = PlayerAnimationData.Create(animation, playerId);
                player.Index = _activePlayers.Count;
                _activePlayers.Add(player);
                _playerAnimations.Add(playerId, player);
            }

            player.Animations.Add(id);
            _animationPlayer.Add(id, player);
        }
    }

    internal void BeginFrame(List<(SendInfo Send, int End)> players, List<AnimationId> ids)
    {
        lock (_playerLock)
        {
            _processingFrame = true;
            foreach (PlayerAnimationData player in _activePlayers)
            {
                ids.AddRange(player.Animations);
                players.Add((player.Send, ids.Count));
            }
        }
    }

    internal void EndFrame()
    {
        lock (_playerLock)
            _processingFrame = false;

        // Only the animation thread starts a frame. Removals now dispose directly.
        try
        {
            foreach ((AnimationId id, IAnimation animation) in _pendingDisposals)
                DisposeAnimation(id, animation);
        }
        finally
        {
            _pendingDisposals.Clear();
        }
    }

    private void DetachPlayer(PlayerAnimationData player)
    {
        _playerAnimations.Remove(player.PlayerId);
        int last = _activePlayers.Count - 1;
        PlayerAnimationData moved = _activePlayers[last];
        _activePlayers[player.Index] = moved;
        moved.Index = player.Index;
        _activePlayers.RemoveAt(last);
    }

    public void RemoveAnimation(AnimationId id)
    {
        if (!id.IsValid)
        {
            return;
        }

        if (!_allAnimations.TryRemove(id, out IAnimation animation))
        {
            _logger.Debug($"{nameof(RemoveAnimation)} Tried to remove animation id {{0}} which is not in the all animations collection", id);
            return;
        }

        lock (_playerLock)
        {
            if (_animationPlayer.TryGetValue(id, out PlayerAnimationData player))
            {
                _animationPlayer.Remove(id);
                player.Animations.Remove(id);
                if (player.Animations.Count == 0)
                {
                    DetachPlayer(player);
                    player.Dispose();
                }
            }

            _groupAnimations.TryRemove(id, out _);

            // Disconnect/unload can remove an animation while OnTick still owns it.
            if (_processingFrame)
            {
                _pendingDisposals.Add((id, animation));
                return;
            }
        }

        DisposeAnimation(id, animation);
    }

    private void DisposeAnimation(AnimationId id, IAnimation animation)
    {
        if (animation.Id != id)
        {
            _logger.Debug($"{nameof(RemoveAnimation)} Animation ID does not match ID: {{0}} Animation.Id: {{1}}", id, animation.Id);
            return;
        }

        animation.Parent?.RemoveChild(animation);
        animation.TryDispose();
    }

    public void CleanupCompletedAnimations()
    {
        foreach ((AnimationId id, IAnimation animation) in _allAnimations.GetEnumeratorPooled(UiFrameworkPlugin.Instance))
        {
            if (animation is IPoolable { IsPooled: true } || id != animation.Id)
            {
                //Somehow the animation was disposed and we didn't remove it.
                RemoveAnimation(id);
                _logger.Debug("Animation ID: {0} is already pooled but still in the All Animations collection", id);
                continue;
            }

            switch (animation.State)
            {
                case AnimationState.Cancelled:
                case AnimationState.Completed:
                case AnimationState.Timeout:
                    RemoveAnimation(id);
                    break;
                case AnimationState.Queued:
                case AnimationState.Delayed:
                case AnimationState.Running:
                    animation.TickCleanup();
                    break;
            }
        }
    }
    
    public void OnPlayerDisconnected(ulong playerId)
    {
        PlayerAnimationData player;
        lock (_playerLock)
        {
            if (_playerAnimations.TryGetValue(playerId, out player))
            {
                DetachPlayer(player);
                foreach (AnimationId id in player.Animations)
                    _animationPlayer.Remove(id);
            }
        }

        if (player != null)
        {
            foreach (AnimationId id in player.Animations)
                RemoveAnimation(id);
            player.Dispose();
        }

        foreach (ISendableAnimation animation in _groupAnimations.Values)
        {
            animation.RemovePlayer(playerId);
        }
    }

    public void CancelPluginAnimations(IUiFrameworkPlugin plugin)
    {
        foreach ((AnimationId id, IAnimation animation) in _allAnimations.GetEnumeratorPooled(UiFrameworkPlugin.Instance))
        {
            if (animation.Id == id && animation.Plugin == plugin)
            {
                RemoveAnimation(id);
            }
        }
    }
    
    public void CancelPlayerAnimations(IUiFrameworkPlugin plugin, ulong playerId)
    {
        foreach (IAnimation animation in _allAnimations.GetEnumeratorPooled(UiFrameworkPlugin.Instance).Values)
        {
            if (animation.Plugin == plugin && animation is ISendableAnimation sendable)
            {
                sendable.RemovePlayer(playerId);
            }
        }
    }

    internal void OnPluginUnloaded(IUiFrameworkPlugin plugin) => CancelPluginAnimations(plugin);
}