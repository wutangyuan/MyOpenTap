# 光模块自动化测试配方（Recipe）

> 适用对象：100G QSFP28 ER4（LAN-WDM 4×25G NRZ）——产线成品测试 FT / QA 抽检
> 实现平台：OpenTAP（TestPlan + TestStep 插件架构）
> 关联设计：`SharedInstrumentDeferredExample.cs`（多工位共用仪表 + 细粒度锁 + 延迟处理）

---

## 0. 配方元信息

| 项目 | 内容 |
|---|---|
| 配方编号 | REC-QSFP28-ER4-FT-001 |
| 模块类型 | 100GBASE-ER4，QSFP28，4 lanes LAN-WDM |
| 线路速率 | 4 × 25.78125 Gb/s，NRZ |
| 测试类别 | 产线 FT（全检）/ QA 抽检 |
| 判定口径 | Pre-FEC BER ≤ 5E-5；Post-FEC BER < 1E-12 |
| 标准依据 | IEEE Std 802.3-2022 Clause 80/87；IEC 61280-1-1/1-2/1-4/1-5/2-2；MSA SFF-8636；Telcordia GR-468-CORE |
| 温点 | 常温 25℃（全检）；高温 70℃ / 低温 0℃（抽检） |

> ⚠️ **限值声明**：下表数值是依据上述标准与 C-LIGHT ER4 规格整理的**参考示例**。量产放行必须以**本产品规格书 / 客户 SPEC** 为准，标准仅给出一致性下限，不同厂商会有更严的内控规格。

---

## 1. 测试系统硬件配置

### 1.1 设备清单

| 设备 | 用途 | 关键指标 | 共享方式 |
|---|---|---|---|
| BERT（误码仪） | 灵敏度 / BER 扫描 | ≥26 Gb/s/lane，PRBS31 | **共享**，光开关切换 |
| 采样示波器 | 眼图 / ER / OMA | ≥40 GHz 带宽，光口 | **共享**，光开关切换 |
| OSA（光谱仪） | 波长 / SMSR | 分辨率 ≤0.1 nm | **共享**，低频次 |
| 光功率计 | 平均光功率校准 | 精度 ±0.1 dB | 共享 |
| VOA（可调衰减器） | 灵敏度扫描 | 步进 <0.1 dB，范围 >30 dB | 每 lane 一路或共享 |
| 光开关矩阵 | 多 lane / 多工位切换 | 4×N，低插损 | 共享核心 |
| 温箱 / TEC 夹具 | 温度控制 | -40~85℃，±2℃ | 按工位 |
| DC 电源 / 测试板 | 供电与 I2C | 3.3 V±5%，SFF-8636 | 每工位 |

### 1.2 并行拓扑

```
            ┌──────── 共享仪表池 ────────┐
            │ BERT │ 示波器 │ OSA │ 功率计 │
            └───────────┬────────────────┘
                        │ 光开关矩阵（细粒度锁保护）
        ┌───────────────┼───────────────┐
    工位1(DUT)      工位2(DUT)   ...  工位N(DUT)
     专属: 电源/温控/VOA        专属资源不冲突
```

- 共享仪表用 `Global\` 命名 Mutex 做细粒度锁，只在"切换+测量"期间持有
- 数据处理（判限、拟合、上传 MES）用 `Results.Defer` 放到后台线程
- 各工位的电源、温控、I2C 属专属资源，可真正并行

---

## 2. 测试项与限值表

### 2.1 发射端（TX / TOSA）

| # | 测试项 | 激励条件 | 限值（参考） | 设备 | 判据 |
|---|---|---|---|---|---|
| T1 | 平均光功率 | PRBS31，25.78G，常温 | 按 SPEC（典型 -2~+4 dBm/lane） | 功率计 | 每 lane 在区间内 |
| T2 | 消光比 ER | 同上 | ≥ 8 dB/lane | 示波器 | 4 lane 全部 ≥8 |
| T3 | OMA | 同上 | 0.1 ~ 4.5 dBm/lane | 示波器 | 在区间内 |
| T4 | 眼图模板 | 同上，标准化模板 | 模板裕量 ≥10%，无触限 | 示波器 | Pass/Fail |
| T5 | 中心波长 | 4 lane LAN-WDM | L0 1295.56 / L1 1300.05 / L2 1304.58 / L3 1309.14 nm，偏差 ±0.5 nm | OSA | 每 lane 偏差内 |
| T6 | SMSR | 同上 | ≥ 30 dB | OSA | ≥30 |
| T7 | TDP（发射+色散代价） | 背靠背 + 光纤 | ≤ 2.5 dB | BERT+示波器 | ≤2.5 |

### 2.2 接收端（RX / ROSA）

| # | 测试项 | 激励条件 | 限值（参考） | 设备 | 判据 |
|---|---|---|---|---|---|
| R1 | 接收灵敏度 | PRBS31，BER=5E-5(Pre-FEC) | OMA ≤ -21.4 dBm/lane | BERT + VOA | 扫描到达标点 |
| R2 | 应力灵敏度 | 加光损伤（ISI/反射） | -18 dBm/lane | BERT + VOA | 达标 |
| R3 | 接收过载 | 高输入功率 | -4.5 dBm/lane | BERT + VOA | BER 仍达标 |
| R4 | LOS 告警 | 断开/恢复光 | Assert ≤100 ms，含迟滞 | BERT + I2C | 告警位置正确 |
| R5 | BER 曲线 | 多点功率扫描 | 单调下降，无错误平台 | BERT | 拟合余量 ≥3 dB |

### 2.3 数字诊断与功能（DDM / SFF-8636）

| # | 测试项 | 限值 | 判据 |
|---|---|---|---|
| D1 | EEPROM 读取 / 厂商 ID | 可识别，校验通过 | Pass |
| D2 | 供电电压 | 3.3 V ±5% | 在区间内 |
| D3 | 温度读数 | -40~85℃，与实测偏差 ≤3℃ | 偏差内 |
| D4 | Tx/Rx 功率读数 | 与功率计偏差 ≤2 dB | 偏差内 |
| D5 | 告警/中断位 | 置位与清除正确 | Pass |

### 2.4 温度与功耗（抽检）

| # | 测试项 | 条件 | 限值 |
|---|---|---|---|
| E1 | 高温工作 | 70℃，稳态 15 min 后测 T1/T2/T5 | 参数仍达标 |
| E2 | 低温工作 | 0℃，同上 | 参数仍达标 |
| E3 | 功耗 | 70℃，满负荷 | ≤ 5.5 W |
| E4 | 温度循环 | -40↔85℃，GR-468-CORE | 无失效（可靠性抽检） |

---

## 3. 测试流程与并行策略

```
[1] 上电 & I2C 握手 & EEPROM 读取        ≈2s    专属资源，全并行
      ↓
[2] 常温 TX 测试 (T1~T7)                ≈45s   共享仪表，光开关切 lane
      ↓  ← 数据采集完成后 Results.Defer 把判限/拟合/上传放后台
[3] 常温 RX 测试 (R1~R5)                ≈60s   最耗时：BER 扫描
      ↓
[4] DDM/告警测试 (D1~D5)                ≈5s    专属资源，全并行
      ↓
[5] 三温抽检 (E1~E4，仅 QA)             ≈20min 仅抽检批次
      ↓
[6] 终判 & MES 上传                     ≈1s    后台完成
```

**关键优化**（与 `SharedInstrumentDeferredExample.cs` 一致）：

1. **步骤 2/3 的共享仪表用细粒度锁**——光开关切换 + 测量期间持锁，测量完立即释放，让下一工位用
2. **每个步骤的判限/曲线拟合/MES 上传用 `Results.Defer`** 放后台，与下一工位的测量重叠
3. **BER 扫描用典型值估算**替代全功率点扫描：先粗扫 3 点拟合，只对边界附近精扫，节拍可降 30~50%
4. **专属资源（电源/温控/I2C）不参与锁**，各工位真正并行

---

## 4. OpenTAP 实现映射

### 4.1 TestStep 类清单

| Step 类 | 对应测试项 | 资源类型 | 关键实现 |
|---|---|---|---|
| `PowerOnAndIdentifyStep` | D1/D2 | 专属（I2C/电源） | 读 EEPROM，校验 ID |
| `TxOpticalPowerStep` | T1 | 共享（功率计） | 细粒度锁 + Defer |
| `EyeAndErStep` | T2/T3/T4 | 共享（示波器） | 光开关切 lane，Defer 判眼图 |
| `WavelengthStep` | T5/T6 | 共享（OSA） | 低频次，Defer |
| `SensitivitySweepStep` | R1/R2/R3/R5 | 共享（BERT+VOA） | 二分/拟合法扫点，Defer 拟合 |
| `LosAlarmStep` | R4/D5 | 专属 + BERT | 断光/恢复，读告警位 |
| `DdmReadStep` | D3/D4 | 专属（I2C） | 读 DDM，对比实测 |
| `TemperatureStep` | E1~E3 | 专属（温箱） | 稳态等待 + 复测 |
| `FinalVerdictStep` | 终判 | 无 | 汇总 verdict，上传 MES |

### 4.2 TestPlan 树状结构（.TapPlan）

```
TestPlan: REC-QSFP28-ER4-FT
├─ Sequence: 初始化
│   ├─ PowerOnAndIdentifyStep
│   └─ DdmReadStep
├─ Parallel: 主测试（N 工位并行）        ← 各工位独立 Session
│   ├─ Station 1: Sequence
│   │   ├─ TxOpticalPowerStep   (lock: DMM)
│   │   ├─ EyeAndErStep         (lock: SCOPE)
│   │   ├─ WavelengthStep       (lock: OSA)
│   │   ├─ SensitivitySweepStep (lock: BERT)
│   │   └─ LosAlarmStep
│   ├─ Station 2: Sequence  ...
│   └─ Station N: Sequence ...
└─ FinalVerdictStep
```

### 4.3 可复用基类

建议抽象一个 `SharedInstrumentStep` 基类，封装：

```csharp
protected TResult WithSharedLock<TResult>(string lockName, Func<TResult> action)
{
    using (SystemWideLock.Acquire(lockName))   // Global\ 命名 Mutex
        return action();                        // 只锁"切换+测量"
}
// 测量之后调用 Results.Defer(() => JudgeAndPublish(data));
```

---

## 5. 判定与数据追溯

| 环节 | 规则 |
|---|---|
| 单 lane 判定 | 每个 lane 独立判 Pass/Fail |
| 模块判定 | 全部 lane、全部测试项通过才 Pass；最严重 verdict 决定模块结果 |
| 复测策略 | Fail 项允许 1 次复测（排除接触不良），复测仍 Fail 判 Fail |
| 数据追溯 | 每项记录：时间戳、工位号、仪表序列号、原始值、限值、verdict、软件版本 |
| 校准关联 | 记录仪表校准有效期，过期仪器的数据标记为"仅供参考" |

---

## 6. 节拍估算与优化

**单模块串行基准**：约 2 + 45 + 60 + 5 = **112 s**（不含三温）

**N 工位并行（共享仪表）估算**：

```
T ≈ T_init + N×(T_tx + T_rx_关键路径) + T_defer_tail
```

- `T_init`、`T_ddm`：专属资源，可完全并行 → 不随 N 增长
- `T_tx`、`T_rx`：共享仪表，受锁串行化 → 随 N 线性增长（物理瓶颈）
- `T_defer_tail`：最后一个工位的后台处理尾巴 ≈ 单项处理时间

**优化优先级**：

| 优先级 | 手段 | 预期收益 |
|---|---|---|
| P0 | BER 扫描改典型值估算 + 边界精扫 | 节拍 -30~50% |
| P0 | 判限/拟合/上传全部 Defer 后台化 | 仪表利用率 → 85%+ |
| P1 | 增加第二套 BERT/示波器，拆分工位组 | 关键路径 -50% |
| P1 | 光开关切换时间优化（预热矩阵） | 每次切换 -0.3~0.5 s |
| P2 | 三温抽检替代全检 | 大幅节省，牺牲覆盖率 |

---

## 7. 参考标准与版本

| 标准 | 用途 | 版本 |
|---|---|---|
| IEEE Std 802.3 | 以太网光接口一致性 | 2022 |
| IEC 61280-1-1 / 1-2 / 1-4 / 1-5 / 2-2 | 功率/光谱/眼图/ER/灵敏度 | 现行 |
| MSA SFF-8636 | QSFP28 管理接口与 DDM | Rev 2.10+ |
| Telcordia GR-468-CORE | 光电器件可靠性 | Issue 2 |
| C-LIGHT ER4 Specification | ER4 具体限值 | 厂商规格 |
| YD/T 2798.1-2025 / 2798.2-2020 | 国内光模块测试方法 | 现行（2795-2015 已废止，不作现行依据） |

---

> **免责声明**：本配方为测试方案模板，限值与流程需结合具体产品规格书、客户 SPEC 及仪表能力确认后使用。产线放行前必须经过 GR&R 与标准件验证。
