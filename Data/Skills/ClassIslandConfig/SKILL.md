---
name: classisland-config
description: 定位 ClassIsland 的实际配置文件并通过岛上助手查询和修改。
---

# ClassIsland 配置

用 `config_get` 查询当前配置和本机实际地址。当前档案与自动化地址随 ClassIsland 所选方案变化，每次以工具结果为准。

| 配置 | 查询方式 | 修改方式 |
| --- | --- | --- |
| ClassIsland 全局设置 | `classisland_settings {}` 列出键、名称及当前值 | 传 `key` 和 `enabled` 修改开关，主题和背景不透明度用 `value`。确认卡片显示旧值、新值和写入位置 |
| 当前课表档案 | `schedule_get_day` 查当日课程，`schedule_set_day` 只带日期查可选课表 | 单日录入用 `schedule_import_draft` 的 `apply_date`。长期课表用 `schedule_save_recurring`，一次提交各星期或单双周的命名日课表 |
| 当前自动化 | `automation_list {}` 查规则和已注册动作、触发器、条件。传 `action_id`、`trigger_id` 或 `condition_id` 查参数示例 | 用 `automation_save` 新建或编辑，按确认卡片核对触发器、条件组合和动作顺序。编辑传 `existing`，仅追加动作用 `append_actions`，保留原条件时省略 `conditions`。启停用 `automation_set_enabled` |
| DutyList 值日 | `duty_get` 查询日期，`duty_set {}` 查询可写位置 | 用 `duty_set` 指定批次、轮换日、时段、项目与名单，在确认卡片核对轮换范围 |

自动化的科目条件在 `condition_id` 查询结果的 `options` 中列出本档案的科目名称与 ID。把对应 ID 填入 `settings.SubjectId`。时间状态使用同一查询返回的枚举值填入 `settings.State`。

挂载的其他 Skill 可在 `SKILL.md` 中写配置文件路径、字段及变更示例。用户在会话中授权相应工作区后，可读取配置字段并提交单项修改草稿。ClassIsland 正在使用的文件由上表所列工具处理，以同步运行时与保存结果。
