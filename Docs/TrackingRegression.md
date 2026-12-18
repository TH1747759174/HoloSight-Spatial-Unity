# PICO 实物追踪离线回归

以 Unity 工程为准。发布仓库保留以前的导出物。以下检查不要求连接头显，不能给出 PICO 上的速度、光学配准误差或 ROM 兼容性结论。

## 在编辑器副本中执行

使用工程指定的 Unity 6000.3.25f1 及 Android 模块，保持项目的包锁定。将 Unity 安装路径放入环境变量 UNITY_EDITOR_PATH。以下命令从工程根目录运行，需要 GPU。测试打开场景后会在内存中移动相机和实体，不保存场景。

~~~powershell
$project = (Get-Location).Path
$unityArgs = @('-batchmode', '-quit', '-projectPath', $project, '-buildTarget', 'Android')
& $env:UNITY_EDITOR_PATH @unityArgs -executeMethod SpatialDemo.Editor.TrackingRegression.Run -logFile "$project/Logs/tracking.log"
& $env:UNITY_EDITOR_PATH @unityArgs -executeMethod SpatialDemo.Editor.SpatialDemoBuilder.VerifyAndroidSpatialPlayerScripts -logFile "$project/Logs/android-check.log"
$env:HOLOSIGHT_APK_PATH = "$project/Builds/HoloSight-Guarded.apk"
& $env:UNITY_EDITOR_PATH @unityArgs -executeMethod SpatialDemo.Editor.SpatialDemoBuilder.BuildSpatialAndroidApk -logFile "$project/Logs/build.log"
~~~

在 Windows 中逐条执行并等待编辑器退出。每个步骤应返回 0，脚本验证还应输出程序集计数，APK 构建应输出 BuildReport 成功结果。编辑器菜单 HoloSight Spatial 下的 3 为旧有自检，4 为独立 APK 构建，5 会重新生成场景及冻结资源，日常验证不需要第 5 项。

## 证据与指标

* TrackingSamples.csv 保存 V5.8 和 V5.9 的 40、26 条 TRACK 记录及日志行号。两版均核对投影面积，只有 V5.9 含 useDep。用原先保留两位小数的输入核对深度分支和融合值，融合容差为 5 mm 加上 72% × 5 mm 的输入舍入误差。日志不是逐帧真值。
* ProbeDepth 用同一 GN 求解器比较已知距离的二维重投影和三维联合优化。在相同投影下收缩物体坐标是人为故障注入，不能确定实机 NOCS 是否存在此偏差。
* Library/TrackingRegression.csv 每行是一帧独立冷启动的候选结果。相机 640×480，fx=fy=407，主点 (319.5,239.5)。复用项目的 SimulatedDepthCamera 160×128 及其标定。该深度仿真和 Android 端的深度映射存在差异，不能用来校准头显。
* 72 个场景由三个距离、六个偏航角、两种背景和两种手部可见性组成。0–35 带托举手，36–71 去掉托举手。clean 使用原始网络输出，contract 按行中 scale 缩放 NOCS，wall 在收缩基础上改为 1.25 m 背景深度，dropout 在收缩基础上禁用深度。测试输入不改变权重或运行时的 NocsScale。
* guarded=False 为旧采样及融合，True 为均匀采样及受保护的两步深度修正。ok 只表示候选通过求解器。positionMm 和 rotationDeg 以场景实体为真值，失败留 NaN。比较误差应同时报告两侧接受数，按 sample 和 scenario 配对后只计算双方均接受的样本。refineMs 只含附加精修耗时。
* Library/TrackingMotion.csv 为按本地提交时钟模拟的 100 次控制器更新。每步 40 ms，先移动相机，再移动相机与物体，之后停帧 20 步，最后恢复。用相机与外壳的世界位姿计分，不将物体真值传给识别器。lock 包含保留旧姿态的宽限期，不能等同于新观测成功。日志中的超时根据最后接受时刻计算。
* Library/Tracking-*.png 是输入示例。模拟中不执行设备传感器、权限、眼显合成或实际 Stage 坐标转换。

## 设备端 A/B

默认使用受保护的求解路径。Unity Inspector 的 OnnxPoseEstimator.guardedPose 支持切换。已有 APK 也可通过启动 Activity 的布尔参数 holosight_guarded 选择路径，false 使用原有 V6 的采样及面积融合，true 启用新的采样和局部精修。每次更改后要冷启动进程。以下只在独立测试机上执行。

~~~text
adb shell am start -S -n com.holosight.spatialdemo/com.unity3d.player.SpatialAdapterPlayerActivity --ez holosight_guarded false
adb shell am start -S -n com.holosight.spatialdemo/com.unity3d.player.SpatialAdapterPlayerActivity --ez holosight_guarded true
~~~

在启动日志确认 guardedPose。A/B 两组共享传感器、超时、校准和先验保护修复。先检查 CALIB 的 leftRigid、rightRigid、hasOp、E 和旋转，再确认 FRAME 中的 HMD*E 或 HMD-IPD。若持续回退，保留原始日志。64 mm 是基线默认值，不能证明标定可用。

FrameId 标识应用每次成功回读的左眼图像，不能保证服务没有复用相同曝光。rgbAgeMs 和 depthAgeMs 根据本地提交时间计算，不能解释为硬件曝光差。采样时间差上限 60 ms、最大提交年龄 180 ms、失锁超时 450 ms 和 35–60 mm 跳变门限均为待验证的工程初值。按相同距离与方向对比静止转头、移动、遮挡、重获、白墙、侧背面，保留 TRACK、FRAME、LOST 及 CALIB 日志。

UI 校准仍读取 V6 的旧偏移键，归零时保存零值。实物微调独立使用 SpatialWeekendController 的 modelLocalOffset（米）和 modelLocalEuler（度），默认均为零。数字孪生演练可以在界面关闭，以便判断实物是否真的失锁。
