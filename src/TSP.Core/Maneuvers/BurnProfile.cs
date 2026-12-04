using System;

namespace TSP.Core.Maneuvers;

/// <summary>
/// 发动机的点火能力：推力、排气速度、点火时的总质量。
///
/// 存在的理由：规划器原来只算"脉冲 Δv"，而实际点火要烧一百多秒。
/// 一百多秒里飞船沿轨道转过十几度，推力方向跟着转，Δv 的**矢量和**就比标量和小一丁点。
/// 在近抛物线转移上"一丁点"就是几万公里，所以规划器必须知道发动机有多弱。
/// </summary>
public readonly record struct BurnProfile(double Thrust, double ExhaustVelocity, double IgnitionMass)
{
    public bool IsUsable => Thrust > 0.0 && ExhaustVelocity > 0.0 && IgnitionMass > 0.0;

    /// <summary>质量流率（kg/s）。</summary>
    public double MassFlowRate => Thrust / ExhaustVelocity;

    /// <summary>烧掉 <paramref name="deltaV"/> 需要的时间（s）。齐奥尔科夫斯基反解。</summary>
    public double Duration(double deltaV)
    {
        if (!IsUsable || deltaV <= 0.0) return 0.0;

        double massFlow = MassFlowRate;
        return IgnitionMass / massFlow * (1.0 - Math.Exp(-deltaV / ExhaustVelocity));
    }

    /// <summary>
    /// 有限推力沿"顺行跟随"方向烧完之后，等效的顺行 Δv 损失比例（0~1）。
    ///
    /// 物理来源：点火过程中速度方向转过 θ = nT，推力跟着转，
    /// 于是积分出来的 Δv **矢量和**只有标量和 sin(θ/2)/(θ/2) 那么大。
    /// 但实际损失只有它的一半 —— 因为航迹本身在重力下弯了，
    /// 抵掉了剩下的一半。系数 0.5 是实测标定的，不是拍的
    /// （见 tests/TSP.Core.Tests/BurnLossDiagnostics.cs：3,131 m/s 的转移
    /// 转了 12.38°，理论 sinc 损失 0.195%，实测 0.104%，正好一半）。
    /// </summary>
    public double EffectiveLoss(double deltaV, double orbitalRate)
    {
        if (!IsUsable) return 0.0;

        double sweep = orbitalRate * Duration(deltaV);
        if (!double.IsFinite(sweep) || sweep <= 1e-9) return 0.0;

        double half = sweep * 0.5;
        double sinc = Math.Sin(half) / half;
        return 0.5 * (1.0 - sinc);
    }

    /// <summary>
    /// 要让**有效**顺行增量为 <paramref name="idealDeltaV"/>，实际该烧多少。
    ///
    /// 损失本身又取决于烧多久，所以迭代两轮就收敛（损失只有千分之一量级）。
    /// </summary>
    public double Compensate(double idealDeltaV, double orbitalRate)
    {
        double applied = idealDeltaV;

        for (int i = 0; i < 3; i++)
        {
            double loss = EffectiveLoss(applied, orbitalRate);
            applied = idealDeltaV / (1.0 - loss);
        }

        return applied;
    }
}
