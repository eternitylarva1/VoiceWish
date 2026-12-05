using System;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish.Wish;

/// <summary>
/// 作用域：
/// 房间：只清「本房间已兑现」的记录，愿望本身跨房间保留（用户要求：中间不要清空）。
/// 战斗：念牌统计每场战斗重新开始，所以柱状图里永远是「本场」的呼声。
/// </summary>
internal static class RoomScopeWatcher
{
    private static RunManager? _attached;
    private static CombatManager? _combat;

    public static void EnsureAttached()
    {
        AttachRoomScope();
        AttachCombatScope();
    }

    private static void AttachRoomScope()
    {
        try
        {
            var rm = RunManager.Instance;
            if (rm == null || ReferenceEquals(rm, _attached)) return;

            if (_attached != null)
            {
                _attached.RoomExited -= OnRoomExited;
                _attached.RoomEntered -= OnRoomEntered;
            }

            rm.RoomExited += OnRoomExited;
            rm.RoomEntered += OnRoomEntered;
            _attached = rm;
            Log.Info("房间作用域已挂上（愿望跨房间保留）");
        }
        catch (Exception ex)
        {
            Log.Error($"挂房间作用域失败：{ex}");
        }
    }

    private static void AttachCombatScope()
    {
        try
        {
            var cm = CombatManager.Instance;
            if (cm == null || ReferenceEquals(cm, _combat)) return;

            if (_combat != null) _combat.CombatBegan -= OnCombatBegan;

            cm.CombatBegan += OnCombatBegan;
            _combat = cm;
            Log.Info("战斗作用域已挂上（每场战斗重开念牌统计）");
        }
        catch (Exception ex)
        {
            Log.Error($"挂战斗作用域失败：{ex}");
        }
    }

    private static void OnCombatBegan(CombatState state)
    {
        try
        {
            WishStats.Reset();
            Boot.FlushStale("开打");
        }
        catch (Exception ex)
        {
            Log.Error($"战斗开始处理失败：{ex}");
        }
    }

    private static void OnRoomExited()
    {
        try
        {
            WishService.OnRoomExit();
        }
        catch (Exception ex)
        {
            Log.Error($"房间退出处理失败：{ex}");
        }
    }

    private static void OnRoomEntered()
    {
        try
        {
            WishService.OnRoomEntered();
            // 每进一个新房间都把上个房间的念牌统计清掉，左侧列表不会拖着一大串旧记录。
            WishStats.Reset();
            Boot.FlushStale("进房间");
        }
        catch (Exception ex)
        {
            Log.Error($"房间进入处理失败：{ex}");
        }
    }
}
