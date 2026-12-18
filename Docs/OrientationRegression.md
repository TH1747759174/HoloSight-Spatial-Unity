# HAC-016 侧面与背面追踪

## 如何对照

使用项目锁定的包，在 Unity 编辑器副本运行。需要实际图形设备，不能加 -nographics。每条命令等待上一步退出。脚本会打开预置场景，调整测试相机和道具，仅将报告写到 Library。旧的 TrackingRegression.Run 保留上一轮采样和深度回归，在 RunOrientation 中比较朝向增强前后。

~~~powershell
$project = (Get-Location).Path
$opts = @('-batchmode','-quit','-projectPath',$project,'-buildTarget','Android')
& $env:UNITY_EDITOR_PATH @opts -executeMethod SpatialDemo.Editor.TrackingRegression.RunOrientation -logFile "$project/Logs/orientation.log"
~~~

- 两组都启用 guardedPose，A 关闭 resolveOrientation，B 开启。A 对应上一轮的均匀采样、受保护的 GN 和面积兜底。B 复用同一个分割结果，加入方向排序、条件式深度修正与时序保护。两组均不把场景真值传给求解器。二者都按设备快速路径执行，修正了原先编辑器在控制器这一层仍绕过设备快速路径的问题。
- 冷启动测试先预热，之后同一图像按样本交替 A/B 先后顺序。对比连续运动时分别重置追踪器，重复渲染相同的确定性轨迹。时间记录实际编辑器耗时，40 ms 是模拟帧间隔，不能据此推断真机帧率。
- 设备端默认开启新版。若需在同一测试包对照，可分别冷启动并核对启动日志的 guardedPose 和 orientation 字段。Activity 的布尔参数 holosight_guarded 保持 true，holosight_orientation 取 false 选择 A、取 true 选择 B。每次重新启动进程后生效。

## 度量与复现边界

- Rotation.csv 覆盖 25 cm 和 45 cm，深浅背景、有手和无手、18 个偏航角及不同俯仰和滚转。每组 144 次，包括原始网络、NOCS 收缩、收缩加 1.25 m 墙面和收缩无深度四种输入。最后两种是合成故障。65 cm 不计入此轮。
- 角误差为估计与真值四元数的最短夹角，超过 90° 计为严重错向，包含绕不同轴的翻转。位置误差为原点的三维欧氏距离。按同场景双方都接受的样本比较误差，另计总接受数和角误差不超过 15° 且位置误差不超过 20 mm 的数量，后者是辅助观察指标。
- 侧面及斜侧按相对 90° 或 270° 偏航差不超过 30° 分组，背面及斜后按距 180° 小于 60° 分组。正侧及正背是上述组中的 90°、180°、270° 子集。极端滚转可能使实际可见面积大幅减少。
- Turns.csv 中的三条连续轨迹各 121 步。第一条从正面转一整圈，第二条从背面反向旋转，第三条中途改变旋转方向。角度与位置均对实际控制器滤波输出计分。locked 表示显示位姿仍有效，accepted 仅在该步有新观测通过时为真。jumpDeg 只比较连续锁定的相邻步。TrackingMotion.csv 单独覆盖停帧和重获。
- Distractors.csv 测试两个背景、四种简单面板和空场，共十组求解器负样本。该结果不能代表真实复杂背景下的误识别率。
- 旧版的 inliers、monoZ 对直接采用模板的路径无意义。direct 表示提前返回，matched 表示采用了模板的方向，recovered 仅指完整求解失败后由模板恢复。atlasMs 只记录匹配，solveMs 包含整次估计与推理回读。FRAME 日志另报 atlas、direct、cost 和 atlasMs。

## 实现思路

1. 从已有 RightJoyConAtlas 取得 144 个视角，每个视角两个主轴方向。按位打包外壳与深色图案。原始资源、模型权重、NocsScale 保持不变。
2. 在网络选出的区域附近估计背景色，利用主轴和尺度归一化物体。用亮暗轮廓、滑轨和按键分布评价方向。对手部遮挡区域降低影响，排除高填充矩形面板，比较局部遮挡时不同尺度的假设。
3. 强证据时用模板几何定姿，避免全局多初值搜索。若用上一帧位置辅助窗口，必须保留新一帧的几何或深度证据，限制历史姿态影响。弱证据时沿用原有估计和防穿墙策略。短暂遮挡可沿用近期角运动趋势，不延长 450 ms 丢失超时。
4. 参考了 [FoundationPose](https://arxiv.org/abs/2312.08344) 的姿态候选排序、[MegaPose](https://proceedings.mlr.press/v205/labbe23a.html) 的渲染与观测比较、[ICG](https://arxiv.org/abs/2203.05334) 的区域与深度互补和 [PoseRBPF](https://www.roboticsproceedings.org/rss15/p49.pdf) 的旋转歧义建模。这里采用预计算模板和有界的方向先验，没有引入论文模型或第二次网络推理。

离线场景使用合成颜色、项目既有 CAD 和模拟深度。测试视角用于开发，不是独立真实数据集。室内光照、反光、运动模糊、真实抓握和 HMD 外参仍需设备验证。
