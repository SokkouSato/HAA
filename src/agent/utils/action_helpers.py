from collections import Counter
from pathlib import Path
import time
import random
import re
import unicodedata
import hanzidentifier
from utils import data_io, match_mgr, proj_path, info_share, logger, ActionContext

try:
    from utils.resource_repo import FILTER_MARKERS, resource_repo
except (ImportError, ModuleNotFoundError):
    resource_repo = None
    FILTER_MARKERS = {
        "jp": ("フィルタ", "全フィルタ解除", "OK", "装備可能のみ"),
        "cn": ("筛选", "解除所有筛选", "确定", "只能装备"),
        "tw": ("篩選", "解除所有篩選", "OK", "只能裝備"),
        "en": ("Filter", "Reset Filter", "OK", "Can be Equipped only"),
    }

class ActUtils:
    DEFAULT_BEGIN = [330, 530, 5, 5]
    DEFAULT_END = [330, 15, 5, 5]
    UI_DATA = resource_repo.get_ui_data() if resource_repo is not None else data_io.read_data(proj_path.UI_FILE)
    FILTER_MARKERS = FILTER_MARKERS

    @staticmethod
    def task_succeeded(result):
        """TaskDetail 即使失败也为真，必须读取任务状态。"""
        return result is not None and result.status.succeeded

    @staticmethod
    def normalize_template_path(path_value):
        if path_value is None:
            return None

        path_str = str(path_value).replace("\\", "/").lstrip("./")
        prefixes = {
            "assets/resource/base/image/",
            "assets/resource/image/",
            "resource/base/image/",
            "resource/image/",
        }
        candidates = [getattr(proj_path, "IMAGE_DIR", None)]
        resource_dir = getattr(proj_path, "RESOURCE_DIR", None)
        if resource_dir is not None:
            candidates.extend([resource_dir / "base" / "image", resource_dir / "image"])
        project_root = getattr(proj_path, "PROJECT_ROOT", None)
        if project_root is not None:
            for image_root in candidates:
                if image_root is None:
                    continue
                try:
                    image_root_rel = Path(image_root).relative_to(project_root).as_posix()
                except (ValueError, TypeError):
                    continue
                prefixes.add(f"{image_root_rel.rstrip('/')}/")

        for prefix in sorted(prefixes, key=len, reverse=True):
            if path_str.startswith(prefix):
                return path_str[len(prefix):]
        return path_str

    @staticmethod
    def if_bottom(lastfingerprint: list, currentfingerprint: list):
        """判断是否还没滑到底部。返回 True 表示还没到底，False 表示到底了（指纹重复）"""
        # 如果当前指纹为空，说明 OCR 没识别到任何内容，视为到底
        if not currentfingerprint:
            return False
        # 上次为空（首次），还没到底
        if not lastfingerprint:
            return True
        # 如果当前指纹中任意元素和上次的重复则认为到底
        for cur in currentfingerprint:
            for las in lastfingerprint:
                if las == cur:
                    return False
        return True

    @staticmethod
    def _to_int_metric(value) -> int:
        if value in (None, "", False):
            return 0
        try:
            return int(float(str(value).strip()))
        except (TypeError, ValueError):
            return 0

    @staticmethod
    def _element_advantage_score(card_element: str | None, preferred_element: str | None) -> int:
        if not preferred_element or not card_element:
            return 0
        elem = str(card_element).strip().lower()
        pref = str(preferred_element).strip().lower()
        if elem == pref:
            return 2
        if elem in ("all", "world", "infinity", "hero"):
            return 1
        disadvantages = {
            "water": "wood",
            "wood": "fire",
            "fire": "water",
        }
        if elem == disadvantages.get(pref):
            return -1
        return 0

    @classmethod
    def choose_best(
        cls,
        res: dict,
        limit: dict,
        keywords: list,
        mode: str = "best",
        preferred_element: str | None = None,
    ):
        """按选择模式返回最佳助战 res_key。

        highest_atk 模式在满足显式 AR/数值门槛后只比较有效 ATK，不再让属性、
        等级、技能或 HP 参与排名；best/first 模式保留原有综合评分行为。
        未填写（为空/None）的条件自动跳过，不再强卡候选。
        """
        candidates: list[tuple[str, dict]] = []
        for char_name_dict in res.values():
            if not isinstance(char_name_dict, dict):
                continue
            for char_id_dict in char_name_dict.values():
                if not isinstance(char_id_dict, dict):
                    continue
                for res_key, res_data in char_id_dict.items():
                    if isinstance(res_key, str) and res_key.startswith("res_") and isinstance(res_data, dict):
                        candidates.append((res_key, res_data))

        logger.debug(f"识别结果数量: {len(candidates)}")
        if not candidates:
            logger.debug("未找到合适的 res_key")
            return ""

        limit = limit if isinstance(limit, dict) else {}
        if isinstance(keywords, str):
            keywords = [keywords]
        active_keywords = []
        for kw in (keywords or []):
            if not kw:
                continue
            raw_limit = limit.get(kw, None)
            if raw_limit in (None, ""):
                # 支持只按字段排序但无最低阈值，或有正阈值时按阈值校验
                active_keywords.append((kw, 0))
            else:
                try:
                    active_keywords.append((kw, int(float(str(raw_limit).strip()))))
                except (TypeError, ValueError):
                    logger.warning(f"关键词 '{kw}' 的限制值无效: {raw_limit}，已默认使用 0")
                    active_keywords.append((kw, 0))

        require_ar = bool(limit.get("AR"))

        def score_candidate(item: tuple[str, dict]):
            _key, data = item
            ar_info = data.get("AR") or {}
            ar_ok = 1 if (not require_ar or ar_info.get("matched", True)) else 0

            passed = 0
            kw_primary = 0
            kw_total = 0
            for idx, (kw, threshold) in enumerate(active_keywords):
                val = cls._to_int_metric(data.get(kw))
                if idx == 0:
                    kw_primary = val
                kw_total += val
                if val >= threshold:
                    passed += 1

            atk_val = cls._to_int_metric(data.get("ATK")) or cls._to_int_metric(data.get("SATK"))
            if mode in ("highest_atk", "fast_highest_atk", "atk"):
                # AR 与用户显式填写的门槛仍是约束；通过约束后 ATK 是唯一排序指标。
                # max() 在同分时保留扫描顺序，避免悄悄退回属性/综合战力评分。
                return (ar_ok, passed, atk_val)

            elem_score = cls._element_advantage_score(data.get("element"), preferred_element)
            level_val = cls._to_int_metric(data.get("Level")) or cls._to_int_metric(data.get("SLevel"))
            skill_val = cls._to_int_metric(data.get("Skill")) or cls._to_int_metric(data.get("SSkill"))
            sa_val = cls._to_int_metric(data.get("S.A.Lv"))
            hp_val = cls._to_int_metric(data.get("HP")) or cls._to_int_metric(data.get("SHP"))
            power_score = (
                level_val * 100
                + atk_val
                + skill_val * 10
                + sa_val * 200
                + int(hp_val * 0.2)
            )
            if mode == "first" and active_keywords:
                return (ar_ok, passed, elem_score, kw_primary, power_score)
            return (ar_ok, passed, elem_score, power_score, kw_total)

        best_key, _best_data = max(candidates, key=score_candidate)
        logger.debug(f"选中的 res_key: {best_key}")
        return best_key
                    
    @staticmethod
    def in_roi(target: list, roi: list):
        """
        判断目标是否在指定区域内
        Args:
            target: 目标坐标 [x, y, width, height]
            roi: 区域坐标 [x, y, width, height]
        Returns:
            bool: 目标是否在区域内
        """
        
        if target[0] > roi[0] and target[1] > roi[1] and target[0] + target[2] <= roi[0] + roi[2] and target[1] + target[3] <= roi[1] + roi[3]:
            return True
        return False

    @staticmethod
    def random_choose(box: list = None):
        """在指定范围内随机选择一个点，范围由box定义，格式为[x, y, width, height]"""
        x1 = int(box[0] + random.randint(0, int(box[2])))
        y1 = int(box[1] + random.randint(0, int(box[3])))
        return x1, y1

    @staticmethod
    def get_list_depth(lst):
        """检测列表的嵌套深度"""
        return 1 + max(map(ActUtils.get_list_depth, lst), default=0) if isinstance(lst, list) else 0

    @staticmethod
    def _run_ocr_and_count_lang(context, roi, max_retries=10, ignore: list = None, compare_list: list = None):
        """执行 OCR 识别并统计语言，返回语言计数字典"""
        jp = cn = tw = en = 0
        retry_count = 0

        ocr_results = []
        while retry_count < max_retries and compare_list is None:
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                break
            retry_count += 1
            context.tasker.controller.post_screencap().wait()
            current_image = context.tasker.controller.cached_image
            ocrresults = context.run_recognition(
                "UtilsOCR",
                current_image,
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "param": {
                                "roi": roi,
                                "expected": [""],
                            }
                        }
                    }
                }
            )

            logger.debug(f"OCR 最佳结果: {ocrresults.best_result}, 过滤后结果总数: {len(ocrresults.filtered_results)}")
            ocr_results = ocrresults.filtered_results
            # 如果成功获取结果，则跳出循环
            if ocrresults.best_result:
                has_valid_text = any(res.text and res.text.strip() for res in ocrresults.filtered_results)
                if has_valid_text:
                    break

            if retry_count < max_retries:
                logger.debug(f"OCR 结果未就绪，正在重试... ({retry_count}/{max_retries})")
                if not ActionContext.sleep_probe(context, retry_count - 1):
                    break
        
        if retry_count >= max_retries:
            logger.warning(f"OCR 已达到最大重试次数，将继续使用空结果")
        
        # 统计各语言数量
        for res in (ocr_results if compare_list is None else compare_list):
            ignore_match = False
            if isinstance(res, str):
                text = res
            else:
                text = res.text
            text = unicodedata.normalize("NFKC", text or "").strip()
            # 道具数量中的 X/× 是乘号，不是英文。保留 Back、EXP 等真实标签。
            if not text or re.fullmatch(r"[xX×]?\s*[\d,]+(?:\.\d+)?\s*[xX×]?", text):
                continue
            if ignore and compare_list is None:
                for ign in ignore:
                    if match_mgr.fuzzy_match(ign, text):
                        logger.debug(f"命中忽略关键词，跳过该结果: {ign}")
                        ignore_match = True
                        break
            
            if ignore_match:
                continue

            # 检查日文假名（平假名和片假名）
            if re.search(r'[\u3040-\u309f\u30a0-\u30ff]', text):
                jp += 1
                continue
            
            # 使用 hanzidentifier 判断中文
            lang_id = hanzidentifier.identify(text)
            if lang_id == hanzidentifier.SIMPLIFIED:
                cn += 1
            elif lang_id == hanzidentifier.TRADITIONAL:
                tw += 1
            elif lang_id == hanzidentifier.MIXED or lang_id == hanzidentifier.BOTH:
                cn += 1
            
            # 含有中日韩文字时，不再把同一条 OCR 结果重复计入英文。
            # 中文界面通常同时显示 LEADER、SUPPORT、Level 等英文标签，
            # 重复计数会让语言投票错误地偏向 en。
            if re.search(r'[a-zA-Z]', text) and not re.search(r'[\u3400-\u9fff]', text):
                en += 1
        
        return {"jp": jp, "cn": cn, "tw": tw, "en": en}

    @staticmethod
    def detect_lang(context, roi, ignore: list = None, compare_list: list = None):
        """
        returns:
            str: "jp"、"cn"、"tw" 或 "en"。画面无证据时沿用已知语言。
            compare_list 只分类文字，不更新界面语言；无证据时返回空字符串。
        """
        jp = cn = tw = en = 0
        max_retries = 10
        
        # 获取需要处理的 ROI 列表
        roi_list = roi if ActUtils.get_list_depth(roi) != 1 else [roi]

        logger.debug(f"语言检测的忽略列表: {ignore}")
        
        # 对每个 ROI 进行 OCR 识别和语言统计
        for current_roi in roi_list:
            lang_counts = ActUtils._run_ocr_and_count_lang(context, current_roi, max_retries, ignore, compare_list)
            jp += lang_counts["jp"]
            cn += lang_counts["cn"]
            tw += lang_counts["tw"]
            en += lang_counts["en"]
        
        # 只要能识别到中日韩文字，就优先在这些语言中投票。
        # 游戏的中文界面包含固定英文标签，不能让这些标签压过中文结果。
        lang_counts = {"jp": jp, "cn": cn, "tw": tw, "en": en}
        cjk_counts = {"jp": jp, "cn": cn, "tw": tw}
        if not any(lang_counts.values()):
            if compare_list is not None:
                return ""
            resolver = getattr(info_share, "session_for", None)
            session = resolver(context) if callable(resolver) else info_share
            previous = session.current_lang
            logger.warning(f"未识别到有效语言文本，保留当前语言: {previous or '未知'}")
            return previous if previous in lang_counts else ""
        if any(cjk_counts.values()):
            result = max(cjk_counts, key=cjk_counts.get)
        else:
            result = max(lang_counts, key=lang_counts.get)
        logger.debug(f"语言检测统计: {lang_counts}, 选中: {result}")
        if compare_list is None:
            resolver = getattr(info_share, "session_for", None)
            session = resolver(context) if callable(resolver) else info_share
            session.current_lang = result
        return result 

    @classmethod
    def get_or_detect_lang(cls, context, roi, ignore: list = None) -> str:
        """优先复用会话已知语种，未知时才触发屏幕 OCR 检测。"""
        resolver = getattr(info_share, "session_for", None)
        session = resolver(context) if callable(resolver) else info_share
        cached = getattr(session, "current_lang", "")
        if cached in cls.FILTER_MARKERS:
            return cached
        return cls.detect_lang(context, roi, ignore=ignore)

    @classmethod
    def choose_filter(cls, context, element: str = None, rarity: int = None, weapon: str = None, AR_mode: bool = False):
        if AR_mode:
            lang_roi = [603,14,676,65]
        else:
            lang_roi = [126,22,508,91]

        lang_mode = cls.get_or_detect_lang(context, lang_roi)
        logger.info(f"检测到的语言模式: {lang_mode}")
        markers = cls.FILTER_MARKERS.get(lang_mode)
        if not markers:
            return False

        for marker, roi in zip([markers[0], markers[1]], [[640,0,340,135], [22,537,375,181]]):
            logger.info(f"尝试点击标记: {marker}，区域: {roi}")       
            open_finish = context.run_task(
                "UtilsOCR",
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "param": {
                                "roi": roi,
                                "expected": marker
                            }
                        },
                        "action":{
                            "type": "Click"
                        },
                        "timeout": 20000
                    }
                }
            )
            if not cls.task_succeeded(open_finish):
                logger.error(f"点击筛选失败: {marker}")
                return False
        
        # 当 AR_mode=True 时，element 和 weapon 可能为 None
        element_path = Path(cls.UI_DATA.get("element", {}).get(element, "")) if element else None
        rarity_path = Path(cls.UI_DATA.get("rarity", {}).get(str(rarity), "")) if rarity else None
        weapon_path = Path(cls.UI_DATA.get("weapon", {}).get(weapon, "")) if weapon else None
        
        if AR_mode:
            path_list = ["ar_mode", rarity_path]
            roi_list = [[53,208,563,144], [667,215,553,114]]
        else: 
            path_list = [element_path, weapon_path, rarity_path]
            roi_list = [[59,216,353,262], [467,215,347,340], [869,216,349,229]]
        
        # 初始化标志变量
        ifsuit_finish = True
        
        for path, roi in zip(path_list, roi_list):
            # 跳过 None 的路径
            if path is None:
                continue
            
            if isinstance(path, Path):
                path = str(path)
            path = cls.normalize_template_path(path)
            if path == "ar_mode":
                ifsuit_finish = context.run_task(
                    "UtilsOCR",
                    pipeline_override={
                        "UtilsOCR": {
                            "recognition": {
                                "param": {
                                    "roi": roi,
                                    "expected": markers[3]
                                }
                            },
                            "action":{
                                "type": "Click"
                            }
                        }
                    }
                )
                if not cls.task_succeeded(ifsuit_finish):
                    return False
                continue
                
            logger.info(f"尝试使用模板点击筛选: {path}")
            template_finish = context.run_task(
                "UtilsTemplateMatch",
                pipeline_override={
                    "UtilsTemplateMatch" :{
                        "recognition":{
                            "param":{
                                "roi": roi,
                                "template": str(path),
                                "order_by": "Score"
                            }
                        },
                        "action":{
                            "type": "Click"
                        }
                    }
                }
            )
            if not cls.task_succeeded(template_finish):
                return False

        filter_finish = context.run_task(
                "UtilsOCR",
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "param": {
                                "expected": markers[2]
                            }
                        },
                        "action":{
                            "type": "Click"
                        }
                    }
                }
            )
        
        if not cls.task_succeeded(filter_finish):
            logger.error(f"确认筛选失败: {element} {rarity}* {weapon}")
            return False
        return True


act_mgr = ActUtils
