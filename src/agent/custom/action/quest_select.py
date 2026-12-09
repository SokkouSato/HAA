from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
import time
import json
import re
from utils import logger, data_io, timeout_mgr, proj_path, info_share


_TEXT_VARIANT_PAIRS = (
    ("（", "("),
    ("）", ")"),
    ("试", "試"),
    ("炼", "煉"),
    ("击", "擊"),
    ("斩", "斬"),
    ("横", "橫"),
    ("无", "無"),
)


def _text_variants(text):
    variants = [text]
    for left, right in _TEXT_VARIANT_PAIRS:
        expanded = []
        for value in variants:
            for candidate in (value, value.replace(left, right), value.replace(right, left)):
                if candidate not in expanded:
                    expanded.append(candidate)
        variants = expanded
    return variants


def normalize_brackets(data):
    """Generate OCR aliases for mixed simplified/traditional text and brackets."""
    if not data:
        return None

    if isinstance(data, list):
        result = []
        for item in data:
            normalized = normalize_brackets(item)
            if normalized is None:
                continue
            values = normalized if isinstance(normalized, list) else [normalized]
            for value in values:
                if value not in result:
                    result.append(value)
        return result

    variants = _text_variants(str(data))
    return variants[0] if len(variants) == 1 else variants


@AgentServer.custom_action("QuestSelect")
class QuestSelect(CustomAction):
    QUEST_ROI = [494, 3, 779, 671]

    def __init__(self):
        super().__init__()
        self.last_len = 0

    @classmethod
    def _recognize_quests(cls, context: Context, expected):
        context.tasker.controller.post_screencap().wait()
        current_image = context.tasker.controller.cached_image
        return context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": cls.QUEST_ROI,
                            "expected": expected,
                            "order_by": "Vertical",
                        }
                    }
                }
            },
        )

    @classmethod
    def _swipe_list(cls, context: Context, begin, end, end_hold: int = 0):
        param = {"begin": begin, "end": end}
        if end_hold is not None:
            param["end_hold"] = end_hold
        return context.run_action(
            "UtilsSwipe",
            box=cls.QUEST_ROI,
            pipeline_override={"UtilsSwipe": {"action": {"param": param}}},
        )

    @staticmethod
    def _record_quest_context(context: Context, folder_name, selected_text: str = "") -> None:
        resolver = getattr(info_share, "session_for", None)
        session = resolver(context) if callable(resolver) else info_share
        folder_desc = " ".join(folder_name) if isinstance(folder_name, list) else str(folder_name or "")
        quest_name = f"{folder_desc} {selected_text}".strip()
        if hasattr(session, "current_quest_name"):
            session.current_quest_name = quest_name

    @staticmethod
    def _click_box(context: Context, box):
        return context.run_action(
            "UtilsClick",
            box,
            pipeline_override={"UtilsClick": {"action": {"param": {"target": box}}}},
        )

    @staticmethod
    def _matches_difficulty(res_text: str, difficulty_candidates) -> bool:
        normalized_text = normalize_brackets(res_text)
        candidates = normalized_text if isinstance(normalized_text, list) else [normalized_text]
        return any(d in text for text in candidates for d in difficulty_candidates)

    @staticmethod
    def _snapshot_texts(ocr_res) -> tuple:
        results = getattr(ocr_res, "filtered_results", None) or getattr(ocr_res, "all_results", None) or []
        return tuple((getattr(r, "text", "") or "").strip() for r in results)

    def _scroll_to_top_smart(self, context: Context, folder_name, difficulty_candidates, tile_mode: bool):
        """先探测当前视野，未命中再向上回顶；列表停滚或命中目标即提前退出。"""
        max_top_swipes = 3 if tile_mode else 5
        prev_snapshot = None
        for idx in range(max_top_swipes):
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return None
            probe = self._recognize_quests(context, folder_name)
            results = getattr(probe, "filtered_results", None) or []
            if tile_mode:
                if getattr(probe, "best_result", None):
                    return probe
            else:
                for res in results:
                    if self._matches_difficulty(res.text, difficulty_candidates):
                        return probe

            all_probe = self._recognize_quests(context, [""])
            snapshot = self._snapshot_texts(all_probe)
            if idx > 0 and snapshot and snapshot == prev_snapshot:
                logger.info(f"列表已到达顶部（连续两屏内容一致），停止上滑（共 {idx} 次）")
                break
            prev_snapshot = snapshot
            logger.info(f"初始向上滑动定位顶部 ({idx + 1}/{max_top_swipes})...")
            self._swipe_list(context, [816, 120, 37, 26], [839, 551, 37, 25], end_hold=0)
        return None

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                return False
            return self._run_impl(context, argv)
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)

    def _run_impl(self, context: Context, argv: CustomAction.RunArg) -> bool:
        param = json.loads(argv.custom_action_param)
        logger.debug(f"原始参数: {param}")
        tile_mode = False
        folder_name = normalize_brackets(param.get("name", ""))
        raw_diff = param.get("difficulty", "")
        if isinstance(raw_diff, str):
            m_num = re.fullmatch(r"[nN]\s*(\d+)", raw_diff.strip())
            if m_num:
                n = m_num.group(1)
                raw_diff = [f"（{n}）", f"({n})", raw_diff.strip()]
        difficulty = normalize_brackets(raw_diff)
        difficulty = difficulty + "級" if difficulty in ["初", "中", "上"] else difficulty
        if not difficulty:
            logger.debug("平铺模式")
            tile_mode = True

        logger.debug(f"目标任务名: {folder_name}")
        logger.debug(f"目标难度: {difficulty}")
        difficulty_candidates = difficulty if isinstance(difficulty, list) else [difficulty]
        difficulty_candidates = [d for d in difficulty_candidates if isinstance(d, str) and d]
        logger.debug(f"难度候选: {difficulty_candidates}")
        if not folder_name and not difficulty_candidates:
            logger.error("未配置目标关卡名称或难度关键词，跳过盲滑直接返回失败")
            return False

        early_hit = self._scroll_to_top_smart(context, folder_name, difficulty_candidates, tile_mode)
        if early_hit is not None:
            if tile_mode and getattr(early_hit, "best_result", None):
                self._record_quest_context(context, folder_name, getattr(early_hit.best_result, "text", ""))
                self._click_box(context, early_hit.best_result.box)
                logger.success(f"选定关卡：{getattr(early_hit.best_result, 'text', '')}")
                return True
            for res in (getattr(early_hit, "filtered_results", None) or []):
                if self._matches_difficulty(res.text, difficulty_candidates):
                    self._record_quest_context(context, folder_name, getattr(res, "text", ""))
                    self._click_box(context, res.box)
                    logger.success(f"选定关卡：{getattr(res, 'text', '')}")
                    return True

        i = 0
        prev_empty_snapshot = None
        empty_stall_count = 0
        while i < 30 and not tile_mode:
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return False
            logger.debug(f"主循环A 迭代第 {i} 次")
            get_quest = self._recognize_quests(context, folder_name)
            results = getattr(get_quest, "filtered_results", None) or []
            if results:
                prev_empty_snapshot = None
                empty_stall_count = 0
                logger.info(f"识别到的任务: {results}")
            else:
                logger.info("未识别到任何任务")

            if results:
                for res in results:
                    logger.info(f"检查难度匹配: OCR结果='{res.text}' vs 难度候选={difficulty_candidates}")
                    if self._matches_difficulty(res.text, difficulty_candidates):
                        logger.info("匹配")
                        self._record_quest_context(context, folder_name, getattr(res, "text", ""))
                        self._click_box(context, res.box)
                        logger.success(f"选定关卡：{getattr(res, 'text', '')}")
                        return True
                    logger.info("不匹配")

                logger.info("当前屏幕的所有结果都不匹配")

                # 分组标题比子关卡向左缩进；标题在底部时先滚动会把它移出屏幕。
                if len(results) == 1 and results[0].box[0] <= 700:
                    header = results[0]
                    result_to_expand = header

                    # 标题靠近底部时，先确认子关卡是否已经展开但在屏幕外。
                    if header.box[1] >= 450:
                        logger.info(f"分组标题位于底部，先上滑确认展开状态: {header}")
                        self._swipe_list(context, [933, 603, 24, 18], [927, 460, 30, 24], end_hold=None)
                        probed_quest = self._recognize_quests(context, folder_name)
                        probed_results = getattr(probed_quest, "filtered_results", None) or []
                        if probed_results:
                            for res in probed_results:
                                if self._matches_difficulty(res.text, difficulty_candidates):
                                    logger.info(f"上滑探测发现目标难度，直接选择: {res}")
                                    self._record_quest_context(context, folder_name, getattr(res, "text", ""))
                                    self._click_box(context, res.box)
                                    logger.success(f"选定关卡：{getattr(res, 'text', '')}")
                                    return True

                            if not (len(probed_results) == 1 and probed_results[0].box[0] <= 700):
                                logger.info("上滑探测发现子关卡，保留当前展开状态")
                                get_quest = probed_quest
                                results = probed_results
                                result_to_expand = None
                            else:
                                result_to_expand = probed_results[0]
                        else:
                            logger.info("上滑探测未识别到结果，暂不点击标题")
                            result_to_expand = None

                    if result_to_expand is not None:
                        logger.info(f"仅识别到折叠分组标题，点击展开: {result_to_expand}")
                        self._click_box(context, result_to_expand.box)
                        logger.info("已展开分组，返回重新识别...")
                        i += 1
                        continue

                # 检查是否只识别了1个子关卡（可能是任务被关闭了）
                elif len(results) == 1:
                    logger.info("仅识别1个子关卡，判断是否任务被关闭...")
                    self._swipe_list(context, [927, 460, 30, 24], [933, 603, 24, 18], end_hold=None)
                    get_quest = self._recognize_quests(context, folder_name)
                    after_results = getattr(get_quest, "filtered_results", None) or []
                    if len(after_results) == 1:
                        logger.info("滑动后仍是1个结果，任务确实是关闭的，点击展开...")
                        for res in after_results:
                            self._click_box(context, res.box)
                        logger.info("已点击展开，返回重新识别...")
                    else:
                        logger.info("滑动后结果数增加，说明任务已展开或找到了新任务")
                else:
                    logger.info("识别到多个结果但都不匹配，先向上滑动查找目标...")
                    self.last_len = len(results)
                    self._swipe_list(context, [933, 603, 24, 18], [927, 460, 30, 24], end_hold=None)
                    get_quest = self._recognize_quests(context, folder_name)
                    up_results = getattr(get_quest, "filtered_results", None) or []
                    if self.last_len > len(up_results):
                        logger.info("结果数减少，说明目标已经过了，向下返回...")
                        self._swipe_list(context, [840, 47, 40, 23], [832, 327, 59, 35], end_hold=None)
                        i += 1
                        continue

                # 继续滑动
                logger.info("向下滑动继续查找...")
                self._swipe_list(context, [839, 551, 37, 25], [816, 120, 37, 26], end_hold=None)
            else:
                all_probe = self._recognize_quests(context, [""])
                empty_snapshot = self._snapshot_texts(all_probe)
                if empty_snapshot and empty_snapshot == prev_empty_snapshot:
                    empty_stall_count += 1
                    if empty_stall_count >= 2:
                        logger.info("列表已到达底部且连续未变化，提前结束查找")
                        return False
                else:
                    empty_stall_count = 0
                prev_empty_snapshot = empty_snapshot
                logger.info("未识别到任何任务，向下滑动...")
                self._swipe_list(context, [832, 327, 59, 35], [840, 47, 40, 23], end_hold=None)

            i += 1

        while i < 30 and tile_mode:
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return False
            logger.debug(f"主循环B 迭代第 {i} 次")
            get_quest = self._recognize_quests(context, folder_name)

            if get_quest and get_quest.best_result:
                self._record_quest_context(context, folder_name, getattr(get_quest.best_result, "text", ""))
                self._click_box(context, get_quest.best_result.box)
                logger.success(f"选定关卡：{getattr(get_quest.best_result, 'text', '')}")
                return True
            else:
                logger.info("未识别到任何任务，向下滑动...")
                self._swipe_list(context, [796, 611, 20, 20], [796, 66, 20, 20], end_hold=None)

            i += 1

        logger.info("========== 主循环已执行30次，任务失败 ==========")
        return False
