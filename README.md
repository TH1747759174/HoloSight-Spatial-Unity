# 透视工坊 · HoloSight (Unity Spatial 源码工程 · V6.0)

本仓库包含 **《透视工坊 · HoloSight》** 的完整 Unity 源码工程（PICO Space Pro / PICO OS 6.3 Spatial Mode），对应 VibeLab Method B Gradle 导出仓库：[HoloSight-Spatial-PICO](https://github.com/TH1747759174/HoloSight-Spatial-PICO)。

## 环境要求

- **Unity 版本**：`6000.3.25f1`（需安装 Android Build Support、IL2CPP、Android SDK & NDK Tools、OpenJDK）
- **目标平台**：Android ARM64 / Vulkan（PICO Unity SDK Spatial 6.3 + SpatialAdapter + XR Hands + Unity Inference Engine 2.5）

## 快速打开与目录结构

```bash
git clone https://github.com/TH1747759174/HoloSight-Spatial-Unity.git
```

用 **Unity Hub** 打开克隆后的根目录，首次导入会自动拉取 `Packages/manifest.json` 依赖。

- **主场景**：`Assets/SpatialDemo/Scenes/SpatialTestDemo.unity`
- **核心运行时脚本**（`Assets/SpatialDemo/Scripts/Runtime/`）：
  - `SpatialWeekendController.cs` — 空间主控、VisionOS 悬浮 UI、3D 空间校准球与统一全局偏移、滑块交互、拆解/透视/XR Hands 状态机
  - `SpatialMlSensorBridge.cs` — PICO OS 6.3 SpatialML VST 双目 RGB + Depth 管线桥接与运行时权限管理
  - `OnnxPoseEstimator.cs` — 端侧 ONNX (`holosight_pose_net.onnx`) 6DoF 位姿求解、白墙孤岛分割、深度防穿墙互验与物理面积定距
  - `SpatialPartSpecimenManager.cs` — 2D 零件列表“破窗揪出” 3D 标本把玩与归位
  - `SpatialHandGestureController.cs` / `SpatialVoiceController.cs` / `SpatialCommandBus.cs` — 手势、语音意图解析与统一指令总线
- **编辑器构建脚本**（`Assets/SpatialDemo/Scripts/Editor/`）：
  - `SpatialDemoBuilder.cs` — 场景一键重建、CJK SDF 字体烘焙、13 项自动化自检与真实 GPU APK 打包入口（菜单：`HoloSight Spatial/...`）
  - `SpatialGpuGlbGuard.cs` — 确保无头（`-nographics`）Gradle 导出自动复用 `PrebuiltGpuSpatial/SpatialAdapterExport/` 中的真实 GPU 烘焙资产，避免字体与材质变灰
- **AI 模型与 3D 资产**：
  - `Assets/Holosight/Models_ML/holosight_pose_net.onnx` — Switch 白右手柄 (`HAC-016`) 4 类分割 + NOCS 权重
  - `Assets/Holosight/Vision/` — CAD 外观校验、几何精修与双目特征配准模块
  - `PrebuiltGpuSpatial/SpatialAdapterExport/` — V6.0 真实 GPU 冻结导出的 SpatialAdapter GLB 资产
