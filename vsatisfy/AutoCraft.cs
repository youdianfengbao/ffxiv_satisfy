using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.Game;
using clib.Extensions;
using clib.TaskSystem;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using System.Threading.Tasks;

namespace Satisfy;

// execute full crafting delivery: teleport to zone, buy ingredients if needed, craft if needed, turn in
public sealed class AutoCraft(NPCInfo npc) : AutoCommon
{
    private readonly ICallGateSubscriber<ushort, int, object> _artisanCraft = Service.PluginInterface.GetIpcSubscriber<ushort, int, object>("Artisan.CraftItem");
    private readonly ICallGateSubscriber<bool> _artisanInProgress = Service.PluginInterface.GetIpcSubscriber<bool>("Artisan.GetEnduranceStatus");

    protected override async Task Execute()
    {
        // 最早入口检测 Artisan 可用性：不可用则不执行任何后续动作（不传送/不寻路/不购买/不制作）
        EnsureArtisanAvailable();

        var remainingTurnins = npc.RemainingTurnins(0);
        if (remainingTurnins <= 0)
            return; // nothing to do

        if (npc.CraftData == null)
            throw new Exception("Craft data is not initialized");

        var turnInItemId = npc.TurnInItems[0];
        var remainingCrafts = remainingTurnins - InventoryManager.GetItemCount(turnInItemId, 1);
        if (remainingCrafts > 0)
        {
            var ingredient = CraftTurnin.GetCraftIngredient(turnInItemId);
            var requiredIngredients = ingredient.count * remainingCrafts;
            var missingIngredients = requiredIngredients - InventoryManager.GetItemCount(ingredient.id, 0);
            if (missingIngredients > 0)
            {
                Status = $"购买素材 {missingIngredients}x {ItemName(ingredient.id)}";
                if (Service.ClientState.TerritoryType == npc.TerritoryId)
                {
                    TrySprint();
                    await MoveToDestination(npc.CraftData.VendorLocation);
                }
                else if (npc.TerritoryId == 1185)
                {
                    // 图莱尤拉: 禁止同区域二次以太之光传送, 否则多层地图寻路会出错
                    await TeleportTo(npc.TerritoryId, npc.CraftData.VendorLocation, allowSameZoneTeleport: false);
                    TrySprint();
                    await MoveToDestination(npc.CraftData.VendorLocation);
                }
                else
                {
                    await TeleportTo(npc.TerritoryId, npc.CraftData.VendorLocation, allowSameZoneTeleport: false);
                    TrySprint();
                    await MoveToDestination(npc.CraftData.VendorLocation);
                }
                await Dismount();
                await BuyFromShop(npc.CraftData.VendorInstanceId, npc.CraftData.VendorShopId, ingredient.id, missingIngredients);
            }
            Status = $"制作 {remainingCrafts}x {ItemName(turnInItemId)}";
            await CraftItem(turnInItemId, remainingCrafts, remainingTurnins);
        }

        Status = $"正在交付 {remainingTurnins}x {ItemName(turnInItemId)}";
        if (Service.ClientState.TerritoryType == npc.TerritoryId)
        {
            TrySprint();
            await MoveToDestination(npc.CraftData.TurnInLocation);
        }
        else if (npc.TerritoryId == 1185)
        {
            // 图莱尤拉: 禁止同区域二次以太之光传送, 否则多层地图寻路会出错
            await TeleportTo(npc.TerritoryId, npc.CraftData.TurnInLocation, allowSameZoneTeleport: false);
            TrySprint();
            await MoveToDestination(npc.CraftData.TurnInLocation);
        }
        else
        {
            await TeleportTo(npc.TerritoryId, npc.CraftData.TurnInLocation, allowSameZoneTeleport: false);
            TrySprint();
            await MoveToDestination(npc.CraftData.TurnInLocation);
        }
        await TurnIn(npc, 0);
    }

    private async Task BuyFromShop(ulong vendorInstanceId, uint shopId, uint itemId, int count)
    {
        using var scope = BeginScope("Buy");
        if (!AgentShop.IsShopOpen(shopId))
        {
            Log("Opening shop...");
            ErrorIf(!AgentShop.OpenShop(vendorInstanceId, shopId), $"Failed to open shop {vendorInstanceId:X}.{shopId:X}");
            await WaitWhile(() => !AgentShop.IsShopOpen(shopId), "WaitForOpen");
            await WaitWhile(() => !Service.Conditions[ConditionFlag.OccupiedInEvent], "WaitForCondition");
        }

        Log("Buying...");
        ErrorIf(!AgentShop.BuyItemFromShop(shopId, itemId, count), $"Failed to buy {count}x {itemId} from shop {vendorInstanceId:X}.{shopId:X}");
        await WaitWhile(() => AgentShop.ShopTransactionInProgress(shopId), "Transaction");
        Log("Closing shop...");
        ErrorIf(!AgentShop.CloseShop(), $"Failed to close shop {vendorInstanceId:X}.{shopId:X}");
        await WaitWhile(() => AgentShop.IsShopOpen(), "WaitForClose");
        await WaitWhile(() => Service.Conditions[ConditionFlag.OccupiedInEvent], "WaitForCondition");
        await NextFrame();
    }

    private async Task CraftItem(uint itemId, int count, int finalCount)
    {
        using var scope = BeginScope("Craft");
        if (CraftTurnin.GetRecipe(itemId) is { RowId: var rowId } && rowId != 0)
        {

            ArtisanCraft((ushort)rowId, count);
            await WaitWhile(() => !ArtisanInProgress(), "WaitStart");
            await WaitWhile(ArtisanInProgress, "WaitProgress");
            await WaitWhile(() => !Service.Conditions[ConditionFlag.PreparingToCraft], "WaitFinish");
            ErrorIf(InventoryManager.GetItemCount(itemId, 1) < finalCount, $"Failed to craft {count}x {ItemName(itemId)}");
            await NextFrame();

            AgentRecipeNote.Close();
            await WaitWhile(() => Service.Conditions[ConditionFlag.Crafting], "WaitCraftClose");
        }
        else
            Error($"Failed to find recipe for {itemId}");
    }

    private void ArtisanCraft(ushort recipe, int count) => _artisanCraft.InvokeAction(recipe, count);
    private bool ArtisanInProgress() => _artisanInProgress.InvokeFunc();

    /// <summary>
    /// 检测 Artisan IPC 是否可用（provider 是否已注册，即插件已安装且已加载）。
    /// 检测方式与 vnavmesh（Movement）/Questionable（AutoGather）对齐：调用只读 IPC
    /// （Artisan.GetEnduranceStatus），provider 未注册时抛 IpcNotReadyError。
    /// </summary>
    private void EnsureArtisanAvailable()
    {
        try
        {
            _artisanInProgress.InvokeFunc();
        }
        catch (IpcNotReadyError)
        {
            Status = "缺少 Artisan 插件";
            Service.Log.Error("AutoCraft: 缺少 Artisan 插件（未安装或未启用），无法自动制作，任务已阻止启动");
            Service.Chat.PrintError("[vsatisfy] 缺少 Artisan 插件：自动制作交付需要安装并启用 Artisan，任务未启动。");
            throw new Exception("缺少 Artisan 插件：请先安装并启用 Artisan 后重试");
        }
    }
}
