using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>核对额外从主钱包转出的 TRX。金额为 null 表示补款待核对，0 表示本次无补款。</summary>
internal sealed record TrxFeeSupplement(decimal? AmountTrx, string HoldReason)
{
    internal static TrxFeeSupplement Review(EnergyPaymentDecision? decision, DirectPaymentFees? fees, long reserveSun,
        decimal? matchedTrx, decimal? mainTrx, bool alreadyFunded, bool platformPaysBandwidth = false)
    {
        // 确认方案为租赁时：本跳不需要燃烧补款；但租金不覆盖带宽费，带宽缺口仍需核对。
        if (decision?.Action == EnergyPaymentAction.Rent)
        {
            var bandwidth = fees?.BandwidthTrx;
            if (bandwidth == null)
                return new(null, "已租能量，但缺少带宽费数值，无法核对匹配地址的带宽支出，已暂停执行。");
            if (matchedTrx is not { } own)
                return new(null, "已租能量，但未取得匹配地址 TRX 余额，无法核对带宽支出，已暂停执行。");
            // 配置了 CatFee 无感节点时带宽由平台承担：匹配地址 TRX 不够也不拦截。
            if (own < bandwidth && !platformPaysBandwidth)
                return new(null, $"已租能量，但匹配地址 TRX 不足以支付带宽费：需要约 {bandwidth:0.######} TRX，现有 {own:0.######} TRX，已暂停执行。");
            return new(0m, "");
        }

        var estimatedFee = fees is { EnergyUsed: > 0, EnergyTrx: >= 0m, BandwidthTrx: >= 0m } ? fees.TotalTrx : null;
        if (matchedTrx is not >= 0m)
            return new(null, estimatedFee == null
                ? "未取得匹配地址的 TRX 余额和第二跳网络费估算，无法核实补款缺口，已暂停执行。"
                : "未取得匹配地址的 TRX 余额，无法核实补款缺口，已暂停执行。");
        if (estimatedFee == null)
            return new(null, "第二跳网络费估算不完整，无法核实补款缺口，已暂停执行。");

        var amount = UsdtAmount.FromSun(reserveSun) - matchedTrx.Value;
        if (amount <= 0m) return new(0m, "");
        if (alreadyFunded) return new(null, "本任务已有 TRX 补款记录，已暂停再次补款，请核对原记录。");
        if (estimatedFee <= matchedTrx)
            return new(null, "匹配地址的 TRX 已覆盖预计网络费，额外补款仅来自预留金额，已暂停执行。");
        if (decision is not { BurnTrx: > 0m })
            return new(null, "补款金额来自固定预留值，无法核实金额，已暂停执行。");
        if (mainTrx is not >= 0m)
            return new(null, "未取得主钱包的 TRX 余额，无法核对这笔额外支出，已暂停执行。");
        if (mainTrx < amount)
            return new(null, $"主钱包 TRX 不足以支付费用补充：现有 {mainTrx:0.######} TRX，低于拟补款的 {amount:0.######} TRX，已暂停执行。");
        return new(amount, "");
    }

    internal long ApprovedSun(DisbursementPreflight? preview, DisbursementRow row, string main, decimal amountUsdt)
    {
        if (AmountTrx is not { } amount) throw new RentalQuoteChangedException(HoldReason);
        if (preview?.HasError == true) throw new RentalQuoteChangedException(preview.Error);
        if (amount == 0m) return 0;
        if (preview?.FundTrx is not { } limit || amount > limit || preview.TaskId != row.Id ||
            preview.MainAddress != main || preview.MatchedAddress != row.MatchedAddress ||
            preview.CAddress != row.CAddress || preview.AmountUsdt != amountUsdt)
            throw new RentalQuoteChangedException("当前转账或 TRX 补款金额超出本次确认范围，已暂停支出。");
        return UsdtAmount.ToSun(amount);
    }
}
