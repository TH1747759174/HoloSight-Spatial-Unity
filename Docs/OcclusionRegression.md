# 握持遮挡与姿态恢复回归

## 运行

使用带 GPU 的编辑器和工程锁定的包。在独立 Unity 验证副本中运行下列命令。遮挡仿真由 EditorApplication.update 分批执行，每 12 个求解步骤和每 24 个渲染步骤让编辑器回收临时分配，完成时自动退出。第一条命令不能加 -quit 或 -nographics。先确认测试进程退出码为零、日志出现 [Grip] completed code=0，再运行后续检查。

~~~powershell
$project = (Get-Location).Path
$opts = @('-batchmode','-projectPath',$project,'-buildTarget','Android')
& $env:UNITY_EDITOR_PATH @opts -executeMethod SpatialDemo.Editor.TrackingRegression.RunOcclusion -logFile "$project/Logs/grips.log"
& $env:UNITY_EDITOR_PATH @opts -quit -executeMethod SpatialDemo.Editor.TrackingRegression.RunOrientation -logFile "$project/Logs/rotation.log"
~~~

RunOcclusion 使用上一轮方向增强版作为 A，对同一组缓存的 RGB-D 观测重置控制器、随机种子、姿态先验和计时。两组都开启 guardedPose 和 resolveOrientation，A 关闭 recoverOcclusion，B 开启。不同轨迹交替 A、B 的先后次序。设置进程环境变量 HS_REVERSE_AB=1 可颠倒先后顺序复测。第二次运行前先保存 Library/Grips.csv，输出会覆盖。另一个入口 RunOrientation 仍保留更早的方向对照、独立冷启动、负样本、停帧重获及 13 项工程检查。冷启动检查与上一轮的比较应对齐两次导出的 Rotation.csv 中 orientation=True 的相同 sample 和 scenario。

同一 APK 可以利用启动 Activity 布尔参数 holosight_recovery 切换。保持 holosight_guarded 和 holosight_orientation 为 true，冷启动后从日志检查 recovery 的值。未指定时启用新版。切换不会修改原始模型和权重。

## 测试输入

Library/Grips.csv 保存 19 组轨迹。每步 40 ms，RGB 640×480，fx=fy=407，深度来自工程模拟器。渲染和真值计分独立于求解，算法只接收相机姿态、观测和自身历史。

| grip | 场景 |
|---|---|
| pinch | 拇指与另一侧的手指对捏 |
| fingers | 四指从侧面包握，遮住摇杆或滑轨 |
| cuff | 深色袖口横跨外壳，叠加手指 |
| palm | 掌心和袖口覆盖，包含完全遮挡 |
| reverse | 从背面反向转动，袖口横遮 |
| swap | 在掌心完全盖住时真实翻面 180° |
| absent / emptyHand | 第 16–46 步移走手柄，分别只剩背景或手指 |
| clearTurn / turn / return | 继承原有无手整圈、浅色背景握持反转和握持往返 |

四种主握姿各三种遮挡行程，中心距离约 26.5、34.4、42.3 cm。行程会同时改变距离、背景或旋转方向，不能据此推导单因素效应。采用胶囊体近似手指、掌心和袖口。用同机位无遮挡手柄的深度像素数作为分母，前景比原表面近超过 2 mm 时计为遮挡，得到 hidden。原始深度掩码不输入识别算法。移走手柄记为 hidden=1。covered 是运行时窗口内的外观遮挡估计，不能代替 hidden。

## 计分

- 主握姿及反例每组 76 步，在第 16 步开始遮挡，第 23–40 步最大行程，第 47 步完全撤去。原有三组连续转动各 121 步，无固定释放时刻。
- 部分重遮挡按 45% ≤ hidden < 90% 统计。hidden ≥ 90% 单独统计错误新观测，完全看不见时允许超时解除显示。保持旧位姿不算新观测。新观测也不能单独证明准确，应同时比较 mm 与 deg。
- 两组均锁定的相同步骤计算三维位置误差和旋转误差中位数。角度大于 90° 计为严重错向，jump 为相邻连续锁定步之间的旋转差。恢复时间以第 47 步为零，寻找连续三步都锁定、位置误差 ≤20 mm、角误差 ≤25° 且至少两步接受新观测的首步。0 ms 表示释放时已经达到该条件，不表示硬件无延迟。
- ms 为本机 ReplayDeviceStep 的墙钟时间，包含 ONNX、回读、几何求解及滤波。控制器首次初始化也在首步内，渲染和测量遮挡比例不计时。inferenceMs 记录输入预处理和推理回读，matchingMs 记录局部搜索与模板比较。25 Hz 仅为仿真时间步。
- fragment 表示采用可见局部，blocked 表示可见证据不足并阻止回退，lock 表示存在可显示的物理位姿，accepted 表示该步通过观测门控。旧姿态从最后观测起 450 ms 超时，搜索参考至多保留到 850 ms，不延长显示锁定。遮挡退出时局部先验权重在 240 ms 内减弱，保留反向保护。
- 回归脚本校验有可见信息时的失锁、错向、新观测、近全遮挡错误更新以及释放后的表现。测试不能替代真实头显的曝光、真实手指材质和快速模糊运动验证。
