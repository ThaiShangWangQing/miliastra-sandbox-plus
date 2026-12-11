#!/usr/bin/env python3
# -*- coding: utf-8 -*-

import os
import re
import sys
import json
from datetime import datetime
from html.parser import HTMLParser
from difflib import SequenceMatcher
from collections import defaultdict
from typing import List, Dict, Tuple, Set, Optional
import copy

# ==================== 路径配置（全部基于脚本自身位置，不依赖绝对路径） ====================
# 目录结构：更新日志内容对比/{综合指南/文档对比/本脚本, 综合指南/<指南网页与目录清单>, 页面内容/<多版本快照>}
SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))          # ...\综合指南\文档对比
GUIDE_DIR = os.path.dirname(SCRIPT_DIR)                         # ...\综合指南
PROJECT_ROOT = os.path.dirname(GUIDE_DIR)                       # ...\更新日志内容对比

BASE_PATH = os.path.join(PROJECT_ROOT, '页面内容')                # 多版本页面快照根目录
OUTPUT_PATH = SCRIPT_DIR                                        # TXT 报告输出目录
HTML_OUTPUT_PATH = os.path.join(SCRIPT_DIR, 'HTML版页面')         # HTML 报告输出目录
LOG_PATH = os.path.join(SCRIPT_DIR, '运行日志')                   # 运行日志目录

# 兜底路径：正常情况下由“指南目录”按版本名自动定位到实际文件
MAIN_GUIDE_PATH = os.path.join(GUIDE_DIR, '原神千星奇域·综合指南.html')
DIRECTORY_TXT_PATH = os.path.join(GUIDE_DIR, '目录链接提取结果_带层级.txt')

NODE_PAGE_SUBPATHS = [
    os.path.join('节点介绍', '服务器节点'),
    os.path.join('节点介绍', '客户端节点')
]

# 外部版本索引配置文件（与脚本同目录）
CONFIG_FILE = os.path.join(SCRIPT_DIR, '对比配置.json')

# 无人配置时使用的默认对比版本
DEFAULT_OLD_VERSION = '月之七'
DEFAULT_NEW_VERSION = '月之八'

SIMILARITY_THRESHOLD = 0.7
HIGH_SIMILARITY_THRESHOLD = 0.9
MIN_DUPLICATE_LENGTH = 50
MAX_DUPLICATE_REPORT = 5

COMMON_TEMPLATES = [
    "点击左上角系统菜单按钮可打开菜单界面",
    "根据奇匠们的建议反馈",
    "对综合指南中存在描述不清晰、有错别字的内容进行了勘误修改",
    "功能是对物件和造物所具有属性",
    "实体的基础信息是与实体模型和位置相关",
    "本目录对创作者",
    "用于设置",
    "功能：",
    "操作逻辑：",
    "使用条件：",
    "注：",
    "注意：",
]

LOG_FILE = None

def init_log():
    """初始化日志文件"""
    global LOG_FILE
    os.makedirs(LOG_PATH, exist_ok=True)
    timestamp = datetime.now().strftime('%Y%m%d_%H%M%S')
    LOG_FILE = os.path.join(LOG_PATH, f'运行日志_{timestamp}.txt')
    
def log(message, level='INFO'):
    """记录日志"""
    if LOG_FILE is None:
        init_log()
    
    timestamp = datetime.now().strftime('%Y-%m-%d %H:%M:%S')
    log_line = f'[{timestamp}] [{level}] {message}\n'
    
    print(log_line.strip())
    
    try:
        with open(LOG_FILE, 'a', encoding='utf-8') as f:
            f.write(log_line)
    except Exception as e:
        print(f"日志写入失败: {e}")


# ==================== 版本索引 / 外部配置 ====================
def parse_cli_args(argv: List[str]) -> Tuple[Optional[str], List[str]]:
    """解析命令行参数：--config=xxx.json 为配置文件，其余为位置参数（模式、旧版本、新版本）"""
    config_path = None
    positional = []

    for arg in argv:
        arg = arg.strip()
        if arg.startswith('--config='):
            config_path = arg.split('=', 1)[1].strip() or None
        elif arg.startswith('--'):
            continue
        elif arg:
            positional.append(arg)

    return config_path, positional


def extract_version_from_filename(filename: str) -> str:
    """从「版本名」页面ID_content_原始.html 这类文件名中取出版本名"""
    match = re.match(r'^「(.+?)」', os.path.basename(filename))
    return match.group(1) if match else ''


def match_version_files(version_files: List[str], old_version: str,
                        new_version: str) -> Tuple[Optional[str], Optional[str]]:
    """按文件名中的「版本名」精确配对旧/新版本文件（精确匹配失败时退回关键字匹配）"""
    version_map = {}
    for file_name in version_files:
        version = extract_version_from_filename(file_name)
        if version and version not in version_map:
            version_map[version] = file_name

    old_file = version_map.get(old_version)
    new_file = version_map.get(new_version)

    if not old_file:
        old_file = next((f for f in version_files if old_version in f), None)
    if not new_file:
        new_file = next((f for f in version_files if new_version in f), None)

    return old_file, new_file


def resolve_config_path(value) -> str:
    """配置里的路径：相对路径按项目根目录解析，绝对路径原样使用，空值返回空串"""
    text = str(value or '').strip()
    if not text:
        return ''
    if os.path.isabs(text):
        return text
    return os.path.abspath(os.path.join(PROJECT_ROOT, text))


def load_compare_config(config_path: str = None) -> Optional[Dict]:
    """读取外部 JSON 配置中要对比的两个版本及相关路径，未配置或非法时返回 None"""
    path = config_path or CONFIG_FILE

    if not os.path.exists(path):
        return None

    try:
        with open(path, 'r', encoding='utf-8-sig') as f:
            data = json.load(f)
    except Exception as e:
        print(f"配置文件解析失败 {path}: {e}")
        return None

    old_version = str(data.get('旧版本', '')).strip()
    new_version = str(data.get('新版本', '')).strip()

    if not old_version or not new_version:
        print(f"配置文件缺少“旧版本/新版本”字段，已忽略: {path}")
        return None

    if old_version == new_version:
        print(f"配置文件中的旧版本与新版本相同，已忽略: {path}")
        return None

    return {
        'config_path': path,
        'old_version': old_version,
        'new_version': new_version,
        'guide_dir': resolve_config_path(data.get('指南目录', '')),
        'guide_html': resolve_config_path(data.get('主指南HTML', '')),
        'directory_txt': resolve_config_path(data.get('目录文件', '')),
        'base_path': resolve_config_path(data.get('页面内容目录', '')),
        'output_path': resolve_config_path(data.get('输出目录', '')),
        'html_output_path': resolve_config_path(data.get('HTML输出目录', '')),
        'log_path': resolve_config_path(data.get('日志目录', '')),
    }


def apply_compare_config(config: Dict):
    """把配置中的路径覆盖到脚本全局常量（未配置的项保持脚本内的默认值）"""
    global BASE_PATH, OUTPUT_PATH, HTML_OUTPUT_PATH, LOG_PATH

    if config.get('base_path'):
        if os.path.isdir(config['base_path']):
            BASE_PATH = config['base_path']
        else:
            print(f"配置的页面内容目录不存在，已忽略: {config['base_path']}")

    if config.get('output_path'):
        OUTPUT_PATH = config['output_path']

    if config.get('html_output_path'):
        HTML_OUTPUT_PATH = config['html_output_path']

    if config.get('log_path'):
        LOG_PATH = config['log_path']


def get_guide_dir(config: Dict = None) -> str:
    """定位存放指南网页与目录提取结果的目录（优先配置，其次取“页面内容”的同级综合指南）"""
    config = config or {}

    if config.get('guide_dir') and os.path.isdir(config['guide_dir']):
        return config['guide_dir']

    candidate = os.path.join(os.path.dirname(BASE_PATH.rstrip('\\/')), '综合指南')
    if os.path.isdir(candidate):
        return candidate

    return GUIDE_DIR


def pick_file_by_keywords(folder: str, *keywords: str) -> str:
    """在目录中按关键字查找文件，返回第一个匹配项（无匹配返回空串）"""
    if not folder or not os.path.isdir(folder):
        return ''

    for name in sorted(os.listdir(folder)):
        full_path = os.path.join(folder, name)
        if os.path.isfile(full_path) and all(k in name for k in keywords):
            return full_path

    return ''


def resolve_version_sources(old_version: str, new_version: str, config: Dict = None) -> Tuple[str, str]:
    """按版本号定位主指南HTML与目录提取结果，避免在脚本里写死某个版本的文件名"""
    config = config or {}
    guide_dir = get_guide_dir(config)

    guide_html = config.get('guide_html', '')
    directory_txt = config.get('directory_txt', '')

    if not guide_html or not os.path.exists(guide_html):
        guide_html = (pick_file_by_keywords(guide_dir, new_version, '.html')
                      or pick_file_by_keywords(guide_dir, old_version, '.html')
                      or pick_file_by_keywords(guide_dir, '.html')
                      or MAIN_GUIDE_PATH)

    if not directory_txt or not os.path.exists(directory_txt):
        directory_txt = (pick_file_by_keywords(guide_dir, new_version, '目录链接提取结果')
                         or pick_file_by_keywords(guide_dir, old_version, '目录链接提取结果')
                         or pick_file_by_keywords(guide_dir, '目录链接提取结果')
                         or DIRECTORY_TXT_PATH)

    return guide_html, directory_txt


class NodePageParser:
    @staticmethod
    def is_chapter(text: str) -> bool:
        """动态判断是否为章节标题（支持任意中文数字编号）"""
        text = text.strip()
        # 匹配中文数字格式：一、xxx，十一、xxx，一百二十三、xxx
        # 中文数字只能包含：零、一、二、三、四、五、六、七、八、九、十、百、千、万
        pattern = r'^([零一二三四五六七八九十百千万]+)、'
        return bool(re.match(pattern, text))
    
    @staticmethod
    def is_node(text: str) -> bool:
        pattern = r'^\d+\.\s*\S+'
        return bool(re.match(pattern, text.strip()))
    
    @staticmethod
    def extract_chapter_info(text: str) -> Tuple[str, str]:
        """提取章节信息（编号和名称）"""
        text = text.strip()
        # 匹配中文数字格式：一、xxx，十一、xxx，一百二十三、xxx
        pattern = r'^([零一二三四五六七八九十百千万]+)、(.+)'
        match = re.match(pattern, text)
        if match:
            return match.group(1), match.group(2).strip()
        return "", text
    
    @staticmethod
    def chinese_to_number(chinese_num: str) -> int:
        """将中文数字转换为整数（支持更大范围）"""
        if not chinese_num:
            return 0
        
        num_map = {
            '零': 0, '一': 1, '二': 2, '三': 3, '四': 4, '五': 5, '六': 6, '七': 7, '八': 8, '九': 9,
            '十': 10, '百': 100, '千': 1000, '万': 10000
        }
        
        result = 0
        temp = 0
        
        for char in chinese_num:
            if char in num_map:
                value = num_map[char]
                if value >= 10:  # 十、百、千、万
                    if temp == 0:
                        temp = value
                    else:
                        temp *= value
                    result += temp
                    temp = 0
                else:  # 零-九
                    temp = value
            else:
                # 未知字符，尝试解析为数字
                try:
                    return int(chinese_num)
                except:
                    return 99999
        
        result += temp
        return result if result > 0 else 99999
    
    @staticmethod
    def extract_node_info(text: str) -> Tuple[str, str]:
        text = text.strip()
        match = re.match(r'^(\d+)\.\s*(.+)', text)
        if match:
            return match.group(1), match.group(2)
        return "", text


class SemanticBlock:
    def __init__(self, block_type: str, content: str = "", metadata: dict = None):
        self.type = block_type
        self.content = content
        self.metadata = metadata or {}
        self.html_content = ""  # 用于存储完整的HTML内容（包含图片等）
        self.position = {}  # 存储位置信息 {'absolute': 绝对位置, 'relative': 相对位置}
        
    def get_normalized_content(self) -> str:
        if isinstance(self.content, str):
            return re.sub(r'\s+', ' ', self.content).strip()
        return str(self.content)


class HeadingBlock(SemanticBlock):
    def __init__(self, level: int, content: str):
        super().__init__(f'heading_h{level}', content, {'level': level})
        self.level = level
        self.number = self._extract_number()
        self.content_without_number = self._remove_number()
        self.class_attr = ""  # 保存class属性（如"no-font-size"）
        self.raw_html = ""  # 存储包含格式的原始HTML内容
        
    def _extract_number(self) -> str:
        match = re.search(r'^([\d\.\、]+)\s*', self.content)
        return match.group(1) if match else ""
    
    def _remove_number(self) -> str:
        return re.sub(r'^([\d\.\、]+)\s*', '', self.content).strip()


class ParagraphBlock(SemanticBlock):
    def __init__(self, content: str):
        super().__init__('paragraph', content)
        self.raw_html = ""  # 存储包含格式的原始HTML内容

    def get_normalized_content(self) -> str:
        # 对于段落，返回纯文本内容用于对比
        if self.content:
            return re.sub(r'\s+', ' ', self.content).strip()
        return ""


class TableBlock(SemanticBlock):
    def __init__(self, rows: List[List[str]]):
        super().__init__('table', '', {'rows': rows})
        self.rows = rows
        self.headers = rows[0] if rows else []
        self.data_rows = rows[1:] if len(rows) > 1 else []
        self.raw_html = ""  # 存储完整的原始HTML表格内容
        self.row_html_map = {}  # 存储行内容到原始HTML的映射
    
    def get_normalized_content(self) -> str:
        return '\n'.join(['|'.join(row) for row in self.rows])
    
    def get_row_key(self, row: List[str]) -> str:
        if row:
            return re.sub(r'\s+', ' ', str(row[0])).strip()
        return ""
    
    def set_row_html_map(self):
        """从raw_html中解析每行的HTML并建立映射"""
        if not self.raw_html:
            return
        
        # 使用栈来正确匹配<tr>标签
        import re
        
        # 查找所有<tr>开始标签的位置
        start_tags = []
        for match in re.finditer(r'<tr[^>]*>', self.raw_html, re.DOTALL):
            start_tags.append((match.start(), match.end(), 'start'))
        
        # 查找所有</tr>结束标签的位置
        for match in re.finditer(r'</tr>', self.raw_html, re.DOTALL):
            start_tags.append((match.start(), match.end(), 'end'))
        
        # 按位置排序
        start_tags.sort(key=lambda x: x[0])
        
        # 使用栈来配对标签
        stack = []
        rows_html = []
        
        for start, end, tag_type in start_tags:
            if tag_type == 'start':
                stack.append(start)
            else:
                if stack:
                    tr_start = stack.pop()
                    # 提取完整的<tr>...</tr>标签
                    row_html = self.raw_html[tr_start:end]
                    rows_html.append(row_html)
        
        for row_html in rows_html:
            # 提取第一列的文本内容作为key（与data_rows的key保持一致）
            # 找到第一个<td>或<th>标签
            first_cell_start = re.search(r'<t[dh][^>]*>', row_html)
            if not first_cell_start:
                continue
            
            # 从第一个单元格开始标签之后查找匹配的结束标签
            after_start = row_html[first_cell_start.end():]
            depth = 1
            pos = 0
            first_cell_end_pos = -1
            
            while pos < len(after_start) and depth > 0:
                if after_start[pos:pos+5] == '</td>' or after_start[pos:pos+5] == '</th>':
                    depth -= 1
                    if depth == 0:
                        first_cell_end_pos = pos + 5
                    pos += 5
                elif after_start[pos:pos+3] == '<td' or after_start[pos:pos+3] == '<th':
                    # 找到新的开始标签，增加深度
                    depth += 1
                    # 跳过标签
                    tag_end = after_start.find('>', pos)
                    if tag_end != -1:
                        pos = tag_end + 1
                    else:
                        pos += 3
                else:
                    pos += 1
            
            if first_cell_end_pos != -1:
                # 提取第一个单元格的内容
                first_cell_html = after_start[:first_cell_end_pos-5]  # 去掉最后的</td>或</th>
                # 去除HTML标签获取纯文本
                text_content = re.sub(r'<[^>]+>', '', first_cell_html).strip()
                text_content = re.sub(r'\s+', ' ', text_content)
                if text_content:
                    self.row_html_map[text_content] = row_html


class ListBlock(SemanticBlock):
    def __init__(self, items: List[str], list_type: str = 'bullet'):
        super().__init__(f'list_{list_type}', '', {'items': items, 'list_type': list_type})
        self.items = items
        self.list_type = list_type
    
    def get_normalized_content(self) -> str:
        return '\n'.join(self.items)


class ImageBlock(SemanticBlock):
    def __init__(self, src: str, alt: str = "", description: str = "", html_content: str = ""):
        filename = os.path.basename(src)
        content_parts = []
        if alt:
            content_parts.append(alt)
        if description:
            content_parts.append(description)
        
        if not content_parts:
            content = f"[图片: {filename}]"
        else:
            content = f"[图片: {' '.join(content_parts)}]"
        
        super().__init__('image', content, {'src': src, 'alt': alt, 'filename': filename})
        self.src = src
        self.alt = alt
        self.description = description
        self.filename = filename
        self.html_content = html_content  # 保留原始HTML内容
    
    def get_image_identifier(self) -> str:
        id_patterns = [
            r'([a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12})',
            r'(mh[\w]+)',
        ]
        
        for pattern in id_patterns:
            match = re.search(pattern, self.filename, re.IGNORECASE)
            if match:
                return match.group(1).lower()
        
        if self.description:
            return self.description[:50]
        if self.alt:
            return self.alt[:50]
        
        return self.filename


class HTMLSemanticParser(HTMLParser):
    """增强版HTML解析器，保留原始HTML内容用于图片渲染"""
    
    def __init__(self):
        super().__init__()
        self.blocks: List[SemanticBlock] = []
        self.current_block = None
        self.current_text = []
        self.in_table = False
        self.table_rows = []
        self.current_row = []
        self.in_list = False
        self.list_items = []
        self.current_list_type = 'bullet'
        self.last_image_src = None
        self.tag_stack = []
        self.skipped_tags = ['script', 'style', 'noscript']
        self.skip_content = False
        self.images_found = []
        self.current_html = []  # 保留原始HTML片段
        self.tag_content_stack = []  # 用于保留标签内的原始HTML
        
        # 新增：自定义列表支持
        self.in_custom_list = False
        self.custom_list_items = []
        self.in_list_content = False
        self.div_class_stack = []  # 跟踪div的class属性
        
        # 新增：位置计数器
        self.block_counter = 0
        
    def handle_starttag(self, tag, attrs):
        attrs_dict = dict(attrs)
        class_attr = attrs_dict.get('class', '')
        
        if tag in self.skipped_tags:
            self.skip_content = True
            return
        
        self.tag_stack.append(tag)
        
        # 保留原始HTML标签
        # 对属性值进行转义处理，特别是处理data-block-mark中的JSON内容
        attrs_parts = []
        for k, v in attrs:
            # 处理None值和转义属性值中的双引号
            if v is None:
                attrs_parts.append(f'{k}')
            else:
                # 转义属性值中的双引号
                v_escaped = v.replace('"', '&quot;')
                attrs_parts.append(f'{k}="{v_escaped}"')
        attrs_str = ' '.join(attrs_parts)
        if attrs_str:
            tag_html = f'<{tag} {attrs_str}>'
        else:
            tag_html = f'<{tag}>'
        self.current_html.append(tag_html)
        
        # 如果当前在段落或标题内，记录标签到段落HTML
        if self.current_block and (isinstance(self.current_block, ParagraphBlock) or isinstance(self.current_block, HeadingBlock)):
            self.current_paragraph_html.append(tag_html)
        
        # 检测自定义列表结构
        if 'list-marker' in class_attr:
            self._finalize_current_block()
            self.in_custom_list = True
            
        if 'list-content' in class_attr:
            self.in_list_content = True
        
        # 检测列表容器
        if 'prosemirror-list-new' in class_attr:
            self._finalize_current_block()
            self.in_custom_list = True
        
        # 记录div的class属性
        if tag == 'div':
            self.div_class_stack.append(class_attr)
            
        if tag in ['h1', 'h2', 'h3', 'h4', 'h5', 'h6']:
            self._finalize_current_block()
            level = int(tag[1])
            self.current_block = HeadingBlock(level, '')
            self.current_text = []
            self.current_paragraph_html = []  # 记录标题内的原始HTML
            # 保存class属性
            if class_attr:
                self.current_block.class_attr = class_attr
            # 记录标题的开始标签
            if attrs_str:
                self.current_paragraph_html.append(f'<{tag} {attrs_str}>')
            else:
                self.current_paragraph_html.append(f'<{tag}>')
            
        elif tag == 'p':
            # 如果在表格内，不创建ParagraphBlock，继续处理
            if self.in_table:
                if attrs_str:
                    self.table_html.append(f'<{tag} {attrs_str}>')
                else:
                    self.table_html.append(f'<{tag}>')
            else:
                self._finalize_current_block()
                self.current_block = ParagraphBlock('')
                self.current_text = []
                self.current_paragraph_html = []  # 记录段落内的原始HTML
            
        elif tag == 'table':
            self._finalize_current_block()
            self.in_table = True
            self.table_rows = []
            self.current_row = []
            self.table_html = []  # 记录表格的原始HTML内容
            self.table_html.append(f'<{tag}>')  # 从table开始记录
            if attrs_str:
                self.table_html[-1] = f'<{tag} {attrs_str}>'
            
        elif tag == 'tr' and self.in_table:
            if self.current_row:
                self.table_rows.append(self.current_row)
            self.current_row = []
            # 记录tr开始标签
            if attrs_str:
                self.table_html.append(f'<{tag} {attrs_str}>')
            else:
                self.table_html.append(f'<{tag}>')
            
        elif tag in ['td', 'th'] and self.in_table:
            self.current_row.append('')
            # 记录td/th开始标签
            if attrs_str:
                self.table_html.append(f'<{tag} {attrs_str}>')
            else:
                self.table_html.append(f'<{tag}>')
        
        elif tag in ['thead', 'tbody', 'tfoot', 'colgroup'] and self.in_table:
            # 记录其他表格相关标签
            if attrs_str:
                self.table_html.append(f'<{tag} {attrs_str}>')
            else:
                self.table_html.append(f'<{tag}>')
        
        elif tag == 'p' and self.in_table:
            # 记录单元格内的段落标签（优先使用原始HTML）
            if hasattr(self, 'pending_p_html') and self.pending_p_html:
                self.table_html.append(self.pending_p_html)
                self.pending_p_html = None
            elif attrs_str:
                self.table_html.append(f'<{tag} {attrs_str}>')
            else:
                self.table_html.append(f'<{tag}>')
        
        elif tag in ['span', 'em', 'strong', 'b', 'i'] and self.in_table:
            # 记录单元格内的内容标签
            if attrs_str:
                self.table_html.append(f'<{tag} {attrs_str}>')
            else:
                self.table_html.append(f'<{tag}>')
            
        elif tag == 'ul':
            self._finalize_current_block()
            self.in_list = True
            self.list_items = []
            self.current_list_type = 'bullet'
            
        elif tag == 'ol':
            self._finalize_current_block()
            self.in_list = True
            self.list_items = []
            self.current_list_type = 'ordered'
            
        elif tag == 'img':
            src = attrs_dict.get('src', '')
            alt = attrs_dict.get('alt', '')
            style = attrs_dict.get('style', '')
            
            # 保留原始URL，不修改 .undefined 后缀（这是正确的格式）
            # if src.endswith('.undefined'):
            #     src = src[:-len('.undefined')] + '.png'
            
            # 保存图片URL到列表（支持多个图片）
            if not hasattr(self, 'pending_images'):
                self.pending_images = []
            self.pending_images.append({'src': src, 'alt': alt, 'style': style})
            self.images_found.append({'src': src, 'alt': alt, 'context': ''})
            
            # 如果在表格内部，将图片添加到当前单元格
            if self.in_table and self.current_row:
                if style:
                    img_html = f'<img src="{src}" alt="{alt}" style="{style}">'
                else:
                    img_html = f'<img src="{src}" alt="{alt}" style="max-width:100%;height:auto;border-radius:6px;border:1px solid #e2e8f0;">'
                if not self.current_row[-1]:  # 检查单元格是否为空
                    self.current_row[-1] = img_html
                else:
                    self.current_row[-1] += img_html
                # 将图片HTML添加到table_html中
                if hasattr(self, 'table_html'):
                    self.table_html.append(img_html)
            
    def handle_endtag(self, tag):
        if tag in self.skipped_tags:
            self.skip_content = False
            return
        
        if self.tag_stack and self.tag_stack[-1] == tag:
            self.tag_stack.pop()
        
        # 保留原始HTML标签
        tag_html = f'</{tag}>'
        self.current_html.append(tag_html)
        
        # 如果当前在表格内，记录表格相关标签和单元格内的内容标签到表格HTML
        if self.in_table and tag in ['table', 'tr', 'td', 'th', 'thead', 'tbody', 'tfoot', 'colgroup', 'p', 'span', 'em', 'strong', 'b', 'i']:
            self.table_html.append(f'</{tag}>')
        
        # 如果当前在段落内，记录结束标签到段落HTML
        if self.current_block and isinstance(self.current_block, ParagraphBlock):
            self.current_paragraph_html.append(tag_html)
        
        # 如果当前在标题内，记录结束标签到段落HTML
        if self.current_block and isinstance(self.current_block, HeadingBlock):
            self.current_paragraph_html.append(tag_html)
        
        if tag in ['h1', 'h2', 'h3', 'h4', 'h5', 'h6']:
            if self.current_block and isinstance(self.current_block, HeadingBlock):
                content = ''.join(self.current_text).strip()
                if content:
                    self.current_block.content = content
                    self.current_block.content_without_number = self.current_block._remove_number()
                    # 保存标题的原始HTML内容（包含格式标签）
                    self.current_block.raw_html = ''.join(self.current_paragraph_html)
                    # 添加位置信息
                    self.block_counter += 1
                    self.current_block.position = {
                        'absolute': self.block_counter,
                        'relative': {'heading_level': self.current_block.level}
                    }
                    self.blocks.append(self.current_block)
            self.current_block = None
            self.current_text = []
            self.current_paragraph_html = []
            
        elif tag == 'p':
            content = ''.join(self.current_text).strip()
            
            # 获取待处理的图片列表
            pending_images = getattr(self, 'pending_images', [])
            
            if pending_images and content and not content.startswith('['):
                # 使用包含描述的图片列表
                for img_info in pending_images:
                    style = img_info.get('style', '')
                    if style:
                        img_html = f'<img src="{img_info["src"]}" alt="{content}" style="{style}">'
                    else:
                        img_html = f'<img src="{img_info["src"]}" alt="{content}" style="max-width:100%;height:auto;border-radius:6px;border:1px solid #e2e8f0;">'
                    image_block = ImageBlock(img_info["src"], "", content, img_html)
                    # 添加位置信息
                    self.block_counter += 1
                    image_block.position = {
                        'absolute': self.block_counter,
                        'relative': {'related_text': content[:30]}
                    }
                    self.blocks.append(image_block)
                    # 更新最近图片的上下文
                    if self.images_found:
                        for img_found in self.images_found:
                            if img_found['src'] == img_info["src"]:
                                img_found['context'] = content
                self.pending_images = []
                
            elif pending_images and not content:
                # 图片在单独的<p>标签中，关联到上一个文本块
                prev_content = ""
                if self.blocks and isinstance(self.blocks[-1], ParagraphBlock):
                    prev_content = self.blocks[-1].content
                
                # 创建包含所有图片的组合
                img_tags = []
                for img_info in pending_images:
                    style = img_info.get('style', '')
                    if style:
                        img_html = f'<img src="{img_info["src"]}" alt="{prev_content}" style="{style}">'
                    else:
                        img_html = f'<img src="{img_info["src"]}" alt="{prev_content}" style="max-width:100%;height:auto;border-radius:6px;border:1px solid #e2e8f0;">'
                    img_tags.append(img_html)
                    # 更新最近图片的上下文
                    for img_found in self.images_found:
                        if img_found['src'] == img_info["src"]:
                            img_found['context'] = prev_content
                
                # 如果有前一个段落块，将图片关联到它
                if self.blocks and isinstance(self.blocks[-1], ParagraphBlock):
                    combined_html = f'<p>{self.blocks[-1].content}</p>' + ''.join(img_tags)
                    self.blocks[-1].html_content = combined_html
                else:
                    # 没有前一个段落，创建独立的ImageBlock
                    for img_info in pending_images:
                        style = img_info.get('style', '')
                        if style:
                            img_html = f'<img src="{img_info["src"]}" alt="" style="{style}">'
                        else:
                            img_html = f'<img src="{img_info["src"]}" alt="" style="max-width:100%;height:auto;border-radius:6px;border:1px solid #e2e8f0;">'
                        image_block = ImageBlock(img_info["src"], "", "", img_html)
                        # 添加位置信息
                        self.block_counter += 1
                        image_block.position = {
                            'absolute': self.block_counter,
                            'relative': {'standalone_image': True}
                        }
                        self.blocks.append(image_block)
                self.pending_images = []
                
            elif content:
                if self.current_block and isinstance(self.current_block, ParagraphBlock):
                    self.current_block.content = content
                    # 保存段落的原始HTML内容（包含格式标签）
                    self.current_block.raw_html = ''.join(self.current_paragraph_html)
                    # 添加位置信息
                    self.block_counter += 1
                    self.current_block.position = {
                        'absolute': self.block_counter,
                        'relative': {'type': 'paragraph'}
                    }
                    self.blocks.append(self.current_block)
            
            self.current_block = None
            self.current_text = []
            self.current_paragraph_html = []
            
        elif tag == 'table':
            # 记录table结束标签
            if hasattr(self, 'table_html'):
                self.table_html.append('</table>')
            if self.current_row:
                self.table_rows.append(self.current_row)
            if self.table_rows:
                table_block = TableBlock(self.table_rows)
                # 保存表格的原始HTML内容
                if hasattr(self, 'table_html'):
                    table_block.raw_html = ''.join(self.table_html)
                # 添加位置信息
                self.block_counter += 1
                table_block.position = {
                    'absolute': self.block_counter,
                    'relative': {'type': 'table'}
                }
                self.blocks.append(table_block)
            self.in_table = False
            self.table_rows = []
            self.current_row = []
            self.table_html = []
            
        elif tag == 'li' and self.in_list:
            item_content = ''.join(self.current_text).strip()
            if item_content:
                self.list_items.append(item_content)
            self.current_text = []
            
        elif tag in ['ul', 'ol']:
            if self.list_items:
                list_block = ListBlock(self.list_items, self.current_list_type)
                # 添加位置信息
                self.block_counter += 1
                list_block.position = {
                    'absolute': self.block_counter,
                    'relative': {'type': f'list_{self.current_list_type}'}
                }
                self.blocks.append(list_block)
            self.in_list = False
            self.list_items = []
            
        elif tag == 'div':
            # 获取当前div的class
            current_class = ''
            if self.div_class_stack:
                current_class = self.div_class_stack.pop()
            
            # 处理自定义列表结构的结束
            # 先检查是否是列表内容的结束
            if self.in_list_content:
                content = ''.join(self.current_text).strip()
                if content:
                    self.custom_list_items.append(content)
                self.in_list_content = False
                self.current_text = []
            
            # 检查是否是自定义列表容器的结束（prosemirror-list-new）
            if self.in_custom_list and 'prosemirror-list-new' in current_class:
                if self.custom_list_items:
                    list_block = ListBlock(self.custom_list_items, 'bullet')
                    # 添加位置信息
                    self.block_counter += 1
                    list_block.position = {
                        'absolute': self.block_counter,
                        'relative': {'type': 'custom_list'}
                    }
                    self.blocks.append(list_block)
                self.in_custom_list = False
                self.custom_list_items = []
            
    def handle_data(self, data):
        if self.skip_content:
            return
            
        data = re.sub(r'\s+', ' ', data).strip()
        if not data:
            return
            
        if self.in_table and self.current_row:
            self.current_row[-1] += data
            # 记录文本到表格HTML
            if hasattr(self, 'table_html'):
                self.table_html.append(data)
            
        elif self.in_list:
            self.current_text.append(data)
        
        # 新增：处理自定义列表内容
        elif self.in_list_content:
            self.current_text.append(data)
            
        elif self.current_block:
            self.current_text.append(data)
            
            # 如果当前块是段落或标题，记录原始HTML数据
            if isinstance(self.current_block, (ParagraphBlock, HeadingBlock)):
                self.current_paragraph_html.append(data)
        
        # 保留文本内容的原始格式
        self.current_html.append(data)
            
    def _finalize_current_block(self):
        if self.current_block and self.current_text:
            content = ''.join(self.current_text).strip()
            if content:
                if isinstance(self.current_block, HeadingBlock):
                    self.current_block.content = content
                    self.blocks.append(self.current_block)
                elif isinstance(self.current_block, ParagraphBlock):
                    self.current_block.content = content
                    self.blocks.append(self.current_block)
        self.current_block = None
        self.current_text = []
        
    def get_blocks(self) -> List[SemanticBlock]:
        self._finalize_current_block()
        return [b for b in self.blocks if b.get_normalized_content()]
    
    def get_raw_html(self) -> str:
        """返回完整的原始HTML内容"""
        return ''.join(self.current_html)


class NodePageComparator:
    """增强版节点页面比较器，提取完整节点内容"""
    
    def __init__(self, old_content: str, new_content: str, old_images: List, new_images: List,
                 old_html: str = "", new_html: str = ""):
        self.old_content = old_content
        self.new_content = new_content
        self.old_images = old_images
        self.new_images = new_images
        self.old_html = old_html
        self.new_html = new_html
        self.results = {
            'chapter_added': [],
            'chapter_removed': [],
            'chapter_renamed': [],
            'chapter_reindexed': [],
            'node_added': [],
            'node_removed': [],
            'node_renamed': [],
            'node_reindexed': [],
            'node_modified': [],
        }
        self._parse_content()
        
    def _parse_content(self):
        self.old_nodes = []
        self.new_nodes = []
        
        old_lines = self.old_content.split('\n')
        new_lines = self.new_content.split('\n')
        
        def parse_lines(lines):
            chapters = []
            current_chapter = None
            current_node = None
            node_content = []
            
            for line in lines:
                line = line.strip()
                if not line:
                    continue
                    
                if NodePageParser.is_chapter(line):
                    if current_node and current_chapter:
                        node_num, node_name = NodePageParser.extract_node_info(current_node)
                        if node_num:
                            current_chapter['nodes'].append({
                                'num': node_num,
                                'name': node_name,
                                'content': '\n'.join(node_content),
                                'images': []
                            })
                    
                    chapter_num, chapter_name = NodePageParser.extract_chapter_info(line)
                    current_chapter = {
                        'num': chapter_num,
                        'name': chapter_name,
                        'nodes': []
                    }
                    chapters.append(current_chapter)
                    current_node = None
                    node_content = []
                    
                elif NodePageParser.is_node(line):
                    if current_node and current_chapter:
                        node_num, node_name = NodePageParser.extract_node_info(current_node)
                        if node_num:
                            current_chapter['nodes'].append({
                                'num': node_num,
                                'name': node_name,
                                'content': '\n'.join(node_content),
                                'images': []
                            })
                    
                    current_node = line
                    node_content = [line]
                    
                elif current_node:
                    node_content.append(line)
            
            if current_node and current_chapter:
                node_num, node_name = NodePageParser.extract_node_info(current_node)
                if node_num:
                    current_chapter['nodes'].append({
                        'num': node_num,
                        'name': node_name,
                        'content': '\n'.join(node_content),
                        'images': []
                    })
            
            return chapters
            
        self.old_chapters = parse_lines(old_lines)
        self.new_chapters = parse_lines(new_lines)
    
    def _extract_node_html(self, html: str, chapter_num: str, node_num: str) -> str:
        """从HTML中提取特定节点的完整HTML内容（包括图片）"""
        if not html:
            return ""
        
        # 提取节点内容：包括节点标题到下一个节点或章节之间的所有内容
        node_pattern = rf'<h2[^>]*><strong>{node_num}\.\s*([^<]+)</strong></h2>(.*?)(?=<h[12]|<div class="table-wrapper">|$)'
        match = re.search(node_pattern, html, re.DOTALL)
        
        if match:
            return match.group(0)
        return ""
    
    def compare(self) -> Dict:
        self._compare_chapters()
        self._compare_nodes()
        return self.results
    
    def _compare_chapters(self):
        old_chapter_map = {ch['num']: ch for ch in self.old_chapters if ch['num']}
        new_chapter_map = {ch['num']: ch for ch in self.new_chapters if ch['num']}
        
        old_nums = set(old_chapter_map.keys())
        new_nums = set(new_chapter_map.keys())
        
        for num in sorted(new_nums - old_nums):
            chapter = new_chapter_map[num]
            # 提取新增章节的完整HTML
            chapter_html = self._extract_chapter_html(self.new_html, num)
            node_list = [f"{n['num']}. {n['name']}" for n in chapter['nodes']]
            self.results['chapter_added'].append({
                'num': num,
                'name': chapter['name'],
                'nodes': chapter['nodes'],
                'html': chapter_html
            })
        
        for num in sorted(old_nums - new_nums):
            chapter = old_chapter_map[num]
            chapter_html = self._extract_chapter_html(self.old_html, num)
            node_list = [f"{n['num']}. {n['name']}" for n in chapter['nodes']]
            self.results['chapter_removed'].append({
                'num': num,
                'name': chapter['name'],
                'nodes': chapter['nodes'],
                'html': chapter_html
            })
        
        for num in old_nums & new_nums:
            old_ch = old_chapter_map[num]
            new_ch = new_chapter_map[num]
            
            if old_ch['name'] != new_ch['name']:
                self.results['chapter_renamed'].append({
                    'old': f"{num}、{old_ch['name']}",
                    'new': f"{num}、{new_ch['name']}"
                })
    
    def _extract_chapter_html(self, html: str, chapter_num: str) -> str:
        """从HTML中提取特定章节的完整HTML内容"""
        if not html:
            return ""
        
        # 提取章节内容：从章节标题到下一个章节标题之间的所有内容
        chapter_pattern = rf'<h1[^>]*><strong>{chapter_num}、([^<]+)</strong></h1>(.*?)(?=<h1|$)'
        match = re.search(chapter_pattern, html, re.DOTALL)
        
        if match:
            return match.group(0)
        return ""
    
    def _extract_node_full_content(self, html: str, chapter_num: str, node_num: str) -> str:
        """从HTML中提取特定节点的完整HTML内容（包括功能描述和参数表格）

        同一节点序号（如 6.）会在多个章节中重复出现，若直接在整页范围内按序号
        匹配，会取到排在前面的其它章节的同序号节点。这里先按章节标题切出章节
        范围，再在章节内定位节点，保证章节与节点内容一一对应。
        """
        if not html:
            return ""

        chapter_html = html
        if chapter_num:
            chapter_match = re.search(
                rf'<h1[^>]*>\s*<strong>\s*{re.escape(chapter_num)}、', html)
            if chapter_match:
                rest = html[chapter_match.end():]
                next_chapter = re.search(r'<h1[^>]*>', rest)
                chapter_html = rest[:next_chapter.start()] if next_chapter else rest

        # 提取节点标题到下一个节点标题（或章节结束）之间的所有内容
        node_pattern = (
            rf'<h2[^>]*>\s*<strong>\s*{re.escape(node_num)}\.\s*([^<]+)</strong></h2>'
            rf'(.*?)(?=<h2[^>]*>\s*<strong>\s*\d+\.|<h1|$)')
        match = re.search(node_pattern, chapter_html, re.DOTALL)
        if match:
            content = match.group(0)
            # 清理多余的标签
            content = self._clean_html(content)
            return content
        return ""
    
    def _clean_html(self, html: str) -> str:
        """清理HTML内容，移除不必要的属性并保留原始图片URL"""
        if not html:
            return ""
        # 移除data-block-mark等不必要的属性
        html = re.sub(r'\s*data-block-mark="[^"]*"', '', html)
        # 清理id属性
        html = re.sub(r'\s*id="[^"]*"', '', html)
        # 保留原始图片URL，不修改 .undefined 后缀（这是正确的格式）
        # html = html.replace('.undefined"', '.png"')
        return html
    
    def _compare_nodes(self):
        old_node_map = {}
        new_node_map = {}
        
        for chapter in self.old_chapters:
            for node in chapter['nodes']:
                key = f"{chapter['num']}_{node['name']}"
                old_node_map[key] = {'chapter': chapter, 'node': node}
        
        for chapter in self.new_chapters:
            for node in chapter['nodes']:
                key = f"{chapter['num']}_{node['name']}"
                new_node_map[key] = {'chapter': chapter, 'node': node}
        
        old_keys = set(old_node_map.keys())
        new_keys = set(new_node_map.keys())
        
        for key in new_keys - old_keys:
            item = new_node_map[key]
            # 提取新增节点的完整HTML内容
            node_html = self._extract_node_full_content(self.new_html, item['chapter']['num'], item['node']['num'])
            self.results['node_added'].append({
                'chapter_num': item['chapter']['num'],
                'chapter_name': item['chapter']['name'],
                'chapter': f"{item['chapter']['num']}、{item['chapter']['name']}",
                'num': item['node']['num'],
                'name': item['node']['name'],
                'content': item['node']['content'],
                'html': node_html
            })
        
        for key in old_keys - new_keys:
            item = old_node_map[key]
            node_html = self._extract_node_full_content(self.old_html, item['chapter']['num'], item['node']['num'])
            self.results['node_removed'].append({
                'chapter_num': item['chapter']['num'],
                'chapter_name': item['chapter']['name'],
                'chapter': f"{item['chapter']['num']}、{item['chapter']['name']}",
                'num': item['node']['num'],
                'name': item['node']['name'],
                'content': item['node']['content'],
                'html': node_html
            })
        
        for key in old_keys & new_keys:
            old_item = old_node_map[key]
            new_item = new_node_map[key]
            
            if old_item['node']['num'] != new_item['node']['num']:
                self.results['node_reindexed'].append({
                    'chapter_num': new_item['chapter']['num'],
                    'chapter_name': new_item['chapter']['name'],
                    'chapter': f"{new_item['chapter']['num']}、{new_item['chapter']['name']}",
                    'old_num': old_item['node']['num'],
                    'new_num': new_item['node']['num'],
                    'name': new_item['node']['name'],
                    'old': f"{old_item['node']['num']}. {old_item['node']['name']}",
                    'new': f"{new_item['node']['num']}. {new_item['node']['name']}"
                })


class HTMLComparator:
    def __init__(self, old_blocks: List[SemanticBlock], new_blocks: List[SemanticBlock], page_path: str = ""):
        self.old_blocks = old_blocks
        self.new_blocks = new_blocks
        self.page_path = page_path
        # 判断是否是附录页面
        self.is_appendix = '附录' in page_path
        self.results = {
            'added': [],
            'removed': [],
            'modified': [],
            'adjusted': [],
            'errors': [],
            'tables': {'added': [], 'removed': [], 'modified': []}
        }
        
    def compare(self) -> Dict:
        # 保持原始顺序进行比较
        old_contents = [(b, b.get_normalized_content()) for b in self.old_blocks]
        new_contents = [(b, b.get_normalized_content()) for b in self.new_blocks]
        
        old_set = set(c for _, c in old_contents)
        new_set = set(c for _, c in new_contents)
        
        # 添加新增的内容（保持原始顺序）
        for block, content in new_contents:
            if content not in old_set and content:
                # paragraph和table类型的内容不进行COMMON_TEMPLATES过滤，因为可能有误判
                if block.type != 'paragraph' and block.type != 'table' and any(t in content for t in COMMON_TEMPLATES):
                    continue
                # 根据块类型添加不同格式的内容
                if block.type == 'image':
                    # 保留完整的图片HTML内容
                    if hasattr(block, 'html_content') and block.html_content:
                        self.results['added'].append(f"[图片] {block.html_content}")
                    else:
                        self.results['added'].append(f"[图片] {block.filename}|{block.src}")
                elif block.type == 'table':
                    # 根据页面类型决定表格输出方式
                    if self.is_appendix:
                        # 附录页面：只显示新增/删除的行，但保留原始HTML样式
                        old_table = None
                        for old_block, _ in old_contents:
                            if old_block.type == 'table':
                                old_table = old_block
                                break
                        
                        # 建立旧表格行的HTML映射
                        old_row_html_map = {}
                        if old_table and hasattr(old_table, 'raw_html') and old_table.raw_html:
                            old_table.set_row_html_map()
                            old_row_html_map = old_table.row_html_map
                        
                        # 建立新表格行的HTML映射
                        if hasattr(block, 'raw_html') and block.raw_html:
                            block.set_row_html_map()
                        
                        # 只添加真正新增的行（使用原始HTML样式）
                        for row in block.data_rows:
                            row_str = ' | '.join(row)
                            if old_table is None or row_str not in set(' | '.join(r) for r in old_table.data_rows) if old_table else True:
                                # 尝试从row_html_map获取原始HTML
                                row_key = re.sub(r'\s+', ' ', str(row[0])).strip() if row else ""
                                if hasattr(block, 'row_html_map') and block.row_html_map and row_key in block.row_html_map:
                                    self.results['added'].append(f"[表格行HTML] {block.row_html_map[row_key]}")
                                else:
                                    self.results['added'].append(f"[表格行] {row_str}")
                    else:
                        # 常规页面：输出完整的表格原始HTML
                        if hasattr(block, 'raw_html') and block.raw_html:
                            self.results['added'].append(f"[表格HTML] {block.raw_html}")
                        else:
                            # 降级处理：逐行比较
                            old_table_rows = {}
                            old_table = None
                            for old_block, _ in old_contents:
                                if old_block.type == 'table':
                                    old_table = old_block
                                    break
                            if old_table:
                                for row in old_table.data_rows:
                                    row_str = ' | '.join(row)
                                    old_table_rows[row_str] = row
                            
                            for row in block.data_rows:
                                row_str = ' | '.join(row)
                                if row_str not in old_table_rows:
                                    self.results['added'].append(f"[表格行] {row_str}")
                elif block.type.startswith('heading_'):
                    # 标题块优先使用原始HTML内容（包含格式）
                    if hasattr(block, 'raw_html') and block.raw_html:
                        self.results['added'].append(block.raw_html)
                    else:
                        self.results['added'].append(content)
                elif block.type == 'paragraph':
                    # 段落块优先使用原始HTML内容（包含格式）
                    if hasattr(block, 'html_content') and block.html_content:
                        self.results['added'].append(block.html_content)
                    elif hasattr(block, 'raw_html') and block.raw_html:
                        self.results['added'].append(block.raw_html)
                    else:
                        self.results['added'].append(content)
                else:
                    self.results['added'].append(content)
        
        # 添加删除的内容（保持原始顺序）
        for block, content in old_contents:
            if content not in new_set and content:
                # paragraph和table类型的内容不进行COMMON_TEMPLATES过滤
                if block.type != 'paragraph' and block.type != 'table' and any(t in content for t in COMMON_TEMPLATES):
                    continue
                if block.type == 'image':
                    if hasattr(block, 'html_content') and block.html_content:
                        self.results['removed'].append(f"[图片] {block.html_content}")
                    else:
                        self.results['removed'].append(f"[图片] {block.filename}|{block.src}")
                elif block.type == 'table':
                    # 根据页面类型决定表格输出方式
                    if self.is_appendix:
                        # 附录页面：只显示新增/删除的行，但保留原始HTML样式
                        new_table = None
                        for new_block, _ in new_contents:
                            if new_block.type == 'table':
                                new_table = new_block
                                break
                        
                        # 建立新表格行的HTML映射
                        new_row_html_map = {}
                        if new_table and hasattr(new_table, 'raw_html') and new_table.raw_html:
                            new_table.set_row_html_map()
                            new_row_html_map = new_table.row_html_map
                        
                        # 建立旧表格行的HTML映射
                        if hasattr(block, 'raw_html') and block.raw_html:
                            block.set_row_html_map()
                        
                        # 只添加真正删除的行（使用原始HTML样式）
                        for row in block.data_rows:
                            row_str = ' | '.join(row)
                            if new_table is None or row_str not in set(' | '.join(r) for r in new_table.data_rows) if new_table else True:
                                # 尝试从row_html_map获取原始HTML
                                row_key = re.sub(r'\s+', ' ', str(row[0])).strip() if row else ""
                                if hasattr(block, 'row_html_map') and block.row_html_map and row_key in block.row_html_map:
                                    self.results['removed'].append(f"[表格行HTML] {block.row_html_map[row_key]}")
                                else:
                                    self.results['removed'].append(f"[表格行] {row_str}")
                    else:
                        # 常规页面：输出完整的表格原始HTML
                        if hasattr(block, 'raw_html') and block.raw_html:
                            self.results['removed'].append(f"[表格HTML] {block.raw_html}")
                        else:
                            # 降级处理：逐行比较
                            new_table_rows = {}
                            new_table = None
                            for new_block, _ in new_contents:
                                if new_block.type == 'table':
                                    new_table = new_block
                                    break
                            if new_table:
                                for row in new_table.data_rows:
                                    row_str = ' | '.join(row)
                                    new_table_rows[row_str] = row
                            
                            for row in block.data_rows:
                                row_str = ' | '.join(row)
                                if row_str not in new_table_rows:
                                    self.results['removed'].append(f"[表格行] {row_str}")
                elif block.type.startswith('heading_'):
                    # 标题块优先使用原始HTML内容（包含格式）
                    if hasattr(block, 'raw_html') and block.raw_html:
                        self.results['removed'].append(block.raw_html)
                    else:
                        self.results['removed'].append(content)
                elif block.type == 'paragraph':
                    # 段落块优先使用原始HTML内容（包含格式）
                    if hasattr(block, 'html_content') and block.html_content:
                        self.results['removed'].append(block.html_content)
                    elif hasattr(block, 'raw_html') and block.raw_html:
                        self.results['removed'].append(block.raw_html)
                    else:
                        self.results['removed'].append(content)
                else:
                    self.results['removed'].append(content)
        
        return self.results
    
    def _group_by_type(self, blocks: List[SemanticBlock]) -> Dict[str, List[SemanticBlock]]:
        grouped = defaultdict(list)
        for block in blocks:
            grouped[block.type].append(block)
        return grouped
    
    def _compare_tables(self, old_tables: List[TableBlock], new_tables: List[TableBlock]):
        old_rows_map = {}
        for table in old_tables:
            for row in table.data_rows:
                key = table.get_row_key(row)
                if key:
                    old_rows_map[key] = row
        
        new_rows_map = {}
        for table in new_tables:
            for row in table.data_rows:
                key = table.get_row_key(row)
                if key:
                    new_rows_map[key] = row
        
        for key in set(new_rows_map.keys()) - set(old_rows_map.keys()):
            self.results['added'].append(f"[表格行] {' | '.join(new_rows_map[key])}")
        
        for key in set(old_rows_map.keys()) - set(new_rows_map.keys()):
            self.results['removed'].append(f"[表格行] {' | '.join(old_rows_map[key])}")
    
    def _compare_images(self, old_images: List[ImageBlock], new_images: List[ImageBlock]):
        old_ids = set(img.get_image_identifier() for img in old_images)
        new_ids = set(img.get_image_identifier() for img in new_images)
        
        for img in new_images:
            if img.get_image_identifier() not in old_ids:
                # 存储完整的URL信息，格式：[图片] filename|url
                self.results['added'].append(f"[图片] {img.filename}|{img.src}")
        
        for img in old_images:
            if img.get_image_identifier() not in new_ids:
                # 存储完整的URL信息，格式：[图片] filename|url
                self.results['removed'].append(f"[图片] {img.filename}|{img.src}")
    
    def _compare_lists(self, old_lists: List[ListBlock], new_lists: List[ListBlock]):
        if not old_lists or not new_lists:
            if new_lists:
                for lst in new_lists:
                    for item in lst.items:
                        if item.strip():
                            self.results['added'].append(f"[列表项] {item}")
            if old_lists:
                for lst in old_lists:
                    for item in lst.items:
                        if item.strip():
                            self.results['removed'].append(f"[列表项] {item}")
            return
        
        old_list = old_lists[0]
        new_list = new_lists[0]
        
        old_items = {item: item for item in old_list.items}
        new_items = {item: item for item in new_list.items}
        
        old_item_set = set(old_items.keys())
        new_item_set = set(new_items.keys())
        
        for key in new_item_set - old_item_set:
            self.results['added'].append(f"[列表项] {key}")
        
        for key in old_item_set - new_item_set:
            self.results['removed'].append(f"[列表项] {key}")
    
    def _compare_text_blocks(self, old_blocks: List[SemanticBlock], new_blocks: List[SemanticBlock]):
        old_contents = [b.get_normalized_content() for b in old_blocks]
        new_contents = [b.get_normalized_content() for b in new_blocks]
        
        old_set = set(old_contents)
        new_set = set(new_contents)
        
        for content in new_set - old_set:
            if not any(t in content for t in COMMON_TEMPLATES):
                self.results['added'].append(content)
        
        for content in old_set - new_set:
            if not any(t in content for t in COMMON_TEMPLATES):
                self.results['removed'].append(content)
    
    def _detect_duplicates_optimized(self):
        seen = {}
        all_blocks = self.new_blocks
        
        for block in all_blocks:
            content = block.get_normalized_content()
            
            if not isinstance(content, str) or len(content) < MIN_DUPLICATE_LENGTH:
                continue
            
            if block.type == 'image':
                continue
            
            is_common_template = False
            for template in COMMON_TEMPLATES:
                if template in content:
                    is_common_template = True
                    break
            if is_common_template:
                continue
            
            content_hash = hash(content)
            
            already_reported = False
            for existing_error in self.results['errors']:
                if content[:50] in existing_error:
                    already_reported = True
                    break
            
            if content_hash in seen and not already_reported:
                if len(self.results['errors']) < MAX_DUPLICATE_REPORT:
                    self.results['errors'].append(f"重复内容: {content[:100]}...")
            
            seen[content_hash] = True


def parse_html_file(file_path: str) -> Tuple[List[SemanticBlock], str, List, str]:
    """解析HTML文件，返回语义块、纯文本、图片列表和原始HTML"""
    try:
        with open(file_path, 'r', encoding='utf-8') as f:
            content = f.read()
    except UnicodeDecodeError:
        try:
            with open(file_path, 'r', encoding='gbk', errors='replace') as f:
                content = f.read()
        except Exception as e:
            print(f"读取文件错误 {file_path}: {e}")
            return [], "", [], ""
    except Exception as e:
        print(f"读取文件错误 {file_path}: {e}")
        return [], "", [], []
    
    parser = HTMLSemanticParser()
    parser.feed(content)
    blocks = parser.get_blocks()
    images = parser.images_found
    raw_html = parser.get_raw_html()
    
    plain_text = '\n'.join([b.content for b in blocks if hasattr(b, 'content')])
    
    return blocks, plain_text, images, raw_html


def find_version_files(folder_path: str) -> List[str]:
    version_files = []
    for file in os.listdir(folder_path):
        if file.endswith('_content_原始.html'):
            version_files.append(file)
    return sorted(version_files)


def find_new_pages(base_path: str) -> List[str]:
    new_pages = []
    
    for root, dirs, files in os.walk(base_path):
        html_files = [f for f in files if f.endswith('_content_原始.html')]
        
        if len(html_files) == 1:
            rel_path = os.path.relpath(root, base_path)
            page_name = os.path.splitext(html_files[0])[0].replace('_content_原始', '')
            full_path = os.path.join(rel_path, page_name)
            new_pages.append(full_path)
    
    return sorted(new_pages)


def is_node_page(folder_path: str) -> bool:
    for sub_path in NODE_PAGE_SUBPATHS:
        node_path = os.path.join(BASE_PATH, sub_path)
        if folder_path.startswith(node_path):
            rel_path = os.path.relpath(folder_path, node_path)
            if rel_path != '.' and '节点' in rel_path:
                return True
            if rel_path.count(os.sep) == 0:
                return False
    return False


def _group_node_reindexed_by_chapter(node_reindexed: List[Dict]) -> Dict:
    """将节点调整按章节分组"""
    grouped = defaultdict(list)
    for item in node_reindexed:
        chapter = item.get('chapter', '')
        grouped[chapter].append(item)
    return grouped


def generate_html_style() -> str:
    """生成HTML样式"""
    return """
        <style>
            * { margin: 0; padding: 0; box-sizing: border-box; }
            body { font-family: 'Microsoft YaHei', 'PingFang SC', sans-serif; background-color: #f5f7fa; line-height: 1.6; }
            .container { display: flex; min-height: 100vh; }
            
            /* 侧边栏样式 */
            .sidebar {
                width: 300px;
                background: #2c3e50;
                color: #ecf0f1;
                position: fixed;
                left: 0;
                top: 0;
                height: 100%;
                overflow-y: auto;
                transform: translateX(-100%);
                transition: transform 0.3s ease;
                z-index: 1000;
                box-shadow: 2px 0 20px rgba(0,0,0,0.3);
            }
            
            .sidebar.open {
                transform: translateX(0);
            }
            
            .sidebar-header {
                padding: 20px;
                background: linear-gradient(135deg, #34495e 0%, #2c3e50 100%);
                border-bottom: 1px solid #34495e;
            }
            
            .sidebar-header h2 {
                font-size: 15px;
                margin-bottom: 5px;
                font-weight: 600;
            }
            
            .sidebar-header p {
                font-size: 12px;
                opacity: 0.7;
            }
            
            /* 目录树样式 - 参考目录风格_侧边栏版.html */
            .sidebar-toc {
                flex: 1;
                padding: 8px 0;
            }
            
            .directory-tree {
                list-style: none;
                padding: 0;
            }
            
            .tree-item {
                list-style: none;
                font-size: 13px;
            }
            
            /* 目录链接样式 */
            .tree-item a {
                display: flex;
                align-items: center;
                padding: 10px 20px 10px 28px;
                color: #bdc3c7;
                text-decoration: none;
                transition: all 0.2s ease;
                cursor: pointer;
                position: relative;
                gap: 10px;
                border-left: 3px solid transparent;
            }
            
            .tree-item a:hover {
                background: #34495e;
                color: #ecf0f1;
                border-left-color: #3498db;
            }
            
            /* 不同层级目录的左边距 - 增加选择器优先级 */
            ul.directory-tree li.tree-item.toc-depth-1 > a { padding-left: 20px !important; }
            ul.directory-tree li.tree-item.toc-depth-2 > a { padding-left: 40px !important; }
            ul.directory-tree li.tree-item.toc-depth-3 > a { padding-left: 60px !important; }
            ul.directory-tree li.tree-item.toc-depth-4 > a { padding-left: 80px !important; }
            ul.directory-tree li.tree-item.toc-depth-5 > a { padding-left: 100px !important; }
            ul.directory-tree li.tree-item.toc-depth-6 > a { padding-left: 120px !important; }
            
            /* 父级目录 - 使用伪元素显示箭头 */
            .tree-item.parent > a::before {
                content: '';
                width: 0;
                height: 0;
                border-top: 4px solid transparent;
                border-bottom: 4px solid transparent;
                border-left: 5px solid #95a5a6;
                transition: transform 0.2s ease;
                margin-right: -8px;
            }
            
            .tree-item.parent.expanded > a::before {
                transform: rotate(90deg);
            }
            
            .tree-item.parent > a {
                font-weight: 500;
            }
            
            /* 子级目录样式 - 不使用圆点 */
            .tree-item.child > a::before {
                content: none;
            }
            
            /* 变化页面高亮样式 - 绿色字体 */
            .tree-item.changed > a,
            .tree-item a.changed-page {
                color: #27ae60;
            }
            
            .tree-item.changed > a:hover,
            .tree-item a.changed-page:hover {
                color: #2ecc71;
            }
            
            /* 子页面变化标记 - 绿色圆点 */
            .change-dot {
                color: #27ae60;
                font-size: 16px;
                margin-left: 4px;
                font-weight: bold;
            }
            
            /* 子目录折叠样式 */
            .children {
                display: none;
            }
            
            .children.show {
                display: block;
            }
            
            /* 侧边栏开关按钮 */
            .sidebar-toggle {
                position: fixed;
                left: 0;
                top: 50%;
                transform: translateY(-50%);
                background: #34495e;
                color: #ecf0f1;
                border: none;
                width: 36px;
                height: 70px;
                border-radius: 0 6px 6px 0;
                cursor: pointer;
                z-index: 1001;
                display: flex;
                flex-direction: column;
                align-items: center;
                justify-content: center;
                transition: all 0.3s;
                box-shadow: 2px 2px 10px rgba(0,0,0,0.2);
            }
            
            .sidebar-toggle:hover {
                background: #4a6785;
                width: 42px;
            }
            
            .sidebar-toggle span {
                font-size: 16px;
                writing-mode: vertical-rl;
                text-orientation: mixed;
                letter-spacing: 2px;
            }
            
            .sidebar-toggle.open {
                left: 300px;
            }
            
            /* 主内容区域 */
            .main-content {
                flex: 1;
                padding: 20px;
                transition: margin-left 0.3s ease;
                margin-left: 0;
                min-height: 100vh;
            }
            
            .sidebar.open ~ .main-content {
                margin-left: 300px;
            }
            
            .header { background: linear-gradient(135deg, #4a69bd 0%, #6a5acd 100%); color: white; padding: 30px; border-radius: 12px; margin-bottom: 25px; box-shadow: 0 4px 20px rgba(74, 105, 189, 0.3); }
            .header h1 { font-size: 26px; margin-bottom: 10px; }
            .header p { opacity: 0.9; font-size: 14px; }
            .page-section { background: white; border-radius: 12px; padding: 25px; margin-bottom: 20px; box-shadow: 0 2px 15px rgba(0,0,0,0.08); }
            .page-title { color: #2d3748; border-bottom: 3px solid #4a69bd; padding-bottom: 12px; margin-bottom: 20px; font-size: 20px; font-weight: 600; }
            .section-title { color: #fff; padding: 10px 20px; border-radius: 6px; margin: 20px 0 15px; font-size: 15px; display: inline-block; font-weight: 500; }
            .section-added { background: linear-gradient(135deg, #28a745 0%, #20c997 100%); }
            .section-removed { background: linear-gradient(135deg, #dc3545 0%, #fd7e14 100%); }
            .section-modified { background: linear-gradient(135deg, #ffc107 0%, #f59e0b 100%); color: #333 !important; }
            .section-adjusted { background: linear-gradient(135deg, #17a2b8 0%, #00bcd4 100%); }
            .section-chapter { background: linear-gradient(135deg, #4a69bd 0%, #6a5acd 100%); }
            .content-list { list-style: none; padding-left: 0; }
            .content-list li { margin-bottom: 10px; padding: 12px 15px; background: #f8fafc; border-radius: 8px; border-left: 4px solid #4a69bd; }
            .content-label { display: inline-block; padding: 2px 8px; border-radius: 4px; font-size: 12px; font-weight: 600; margin-right: 8px; color: white; }
            .chapter-group { margin-bottom: 15px; }
            .chapter-label { font-weight: 600; color: #4a69bd; margin-bottom: 8px; padding: 8px 12px; background: #e8eef7; border-radius: 6px; display: inline-block; }
            .node-item { margin-left: 20px; padding: 8px 12px; background: #fff; border: 1px solid #e2e8f0; border-radius: 6px; margin-bottom: 6px; }
            .modified-text { color: #333; }
            .old-text { text-decoration: line-through; color: #dc3545; margin-right: 10px; font-weight: 400; }
            .new-text { color: #28a745; font-weight: 500; }
            .arrow { color: #666; margin: 0 8px; }
            .image-inline { display: inline-block; max-width: 200px; max-height: 150px; margin-left: 10px; border-radius: 4px; vertical-align: middle; border: 2px solid #e2e8f0; }
            .compare-row { display: flex; align-items: center; flex-wrap: wrap; gap: 10px; }
            .table-container { margin: 15px 0; overflow-x: auto; border-radius: 8px; border: 1px solid #e2e8f0; }
            .diff-table { width: 100%; border-collapse: collapse; }
            .diff-table th { background: #4a69bd; color: white; padding: 12px; text-align: left; font-weight: 500; }
            .diff-table td { padding: 10px 12px; border-bottom: 1px solid #e2e8f0; }
            .diff-table tr:nth-child(even) { background: #f8fafc; }
            .diff-table tr:hover { background: #e8eef7; }
            .stats-box { display: grid; grid-template-columns: repeat(auto-fit, minmax(160px, 1fr)); gap: 15px; margin-bottom: 25px; }
            .stat-item { background: white; padding: 22px; border-radius: 12px; text-align: center; box-shadow: 0 2px 15px rgba(0,0,0,0.08); transition: transform 0.2s; }
            .stat-item:hover { transform: translateY(-3px); }
            .stat-value { font-size: 32px; font-weight: bold; color: #4a69bd; }
            .stat-label { color: #64748b; font-size: 14px; margin-top: 5px; }
            .toc { display: none; }
            .no-changes { color: #94a3b8; font-style: italic; padding: 20px; text-align: center; background: #f8fafc; border-radius: 8px; }
            .node-full-content { margin-left: 20px; padding: 15px; background: #f8fafc; border-radius: 8px; margin-top: 10px; }
            .node-content-title { font-weight: 600; color: #4a69bd; margin-bottom: 8px; }
            .code-block { background: #2d2d2d; color: #f8f8f2; padding: 15px; border-radius: 8px; font-family: 'Consolas', 'Monaco', monospace; font-size: 14px; overflow-x: auto; }
            /* 原始HTML内容样式 */
            .node-html-content { background: #fff; border: 1px solid #e2e8f0; border-radius: 8px; padding: 15px; margin-top: 10px; }
            .node-html-content h2 { color: #2d3748; font-size: 16px; margin: 10px 0; padding-bottom: 8px; border-bottom: 2px solid #4a69bd; }
            .node-html-content img { max-width: 100%; height: auto; margin: 10px 0; border-radius: 6px; border: 1px solid #e2e8f0; }
            .node-html-content table { width: 100%; border-collapse: collapse; margin: 15px 0; font-size: 14px; }
            .node-html-content table th { background: #4a69bd; color: white; padding: 10px; text-align: left; }
            .node-html-content table td { padding: 8px 10px; border: 1px solid #e2e8f0; }
            .node-html-content table tr:nth-child(even) { background: #f8fafc; }
            .node-html-content p { margin: 8px 0; line-height: 1.6; }
            .node-html-content strong { color: #2d3748; }
            .chapter-html-content { background: #f0f4ff; border: 2px solid #4a69bd; border-radius: 8px; padding: 15px; margin: 10px 0; }
            .old-node-html { background: #fff5f5; border-color: #dc3545; }
            .new-node-html { background: #f0fff0; border-color: #28a745; }
            .image-compare { display: flex; align-items: center; gap: 20px; margin: 10px 0; }
            .image-compare-item { text-align: center; }
            .image-compare-item img { max-width: 100%; border-radius: 6px; border: 2px solid #e2e8f0; }
            .image-compare-label { font-size: 12px; color: #666; margin-top: 5px; }
            /* 表格原始HTML样式 */
            .raw-table-wrapper { overflow-x: auto; margin: 15px 0; border-radius: 8px; border: 1px solid #e2e8f0; }
            .raw-table-wrapper table { width: 100%; border-collapse: collapse; }
            .raw-table-wrapper table th { background: #4a69bd; color: white; padding: 12px; text-align: left; font-weight: 500; }
            .raw-table-wrapper table td { padding: 10px 12px; border-bottom: 1px solid #e2e8f0; }
            .raw-table-wrapper table tr:nth-child(even) { background: #f8fafc; }
            .raw-table-wrapper table img { max-width: 100%; height: auto; border-radius: 4px; }
            
            /* 图片自适应 */
            img { max-width: 100%; height: auto; cursor: pointer; }
            
            /* 图片预览模态框 */
            .image-modal {
                display: none;
                position: fixed;
                z-index: 2000;
                padding-top: 50px;
                left: 0;
                top: 0;
                width: 100%;
                height: 100%;
                overflow: auto;
                background-color: rgba(0,0,0,0.9);
            }
            
            .image-modal-content {
                margin: auto;
                display: block;
                max-width: 90%;
                max-height: 90vh;
                border-radius: 8px;
                box-shadow: 0 4px 20px rgba(0,0,0,0.3);
            }
            
            .image-modal-content:hover {
                opacity: 0.9;
            }
            
            .image-modal-close {
                position: absolute;
                top: 20px;
                right: 35px;
                color: #f1f1f1;
                font-size: 40px;
                font-weight: bold;
                transition: 0.3s;
                cursor: pointer;
            }
            
            .image-modal-close:hover,
            .image-modal-close:focus {
                color: #bbb;
                text-decoration: none;
                cursor: pointer;
            }
            
            .image-modal-caption {
                margin: auto;
                display: block;
                width: 80%;
                max-width: 700px;
                text-align: center;
                color: #ccc;
                padding: 10px 0;
                height: 50px;
            }
            
            /* 图片点击提示 */
            .clickable-image {
                cursor: pointer;
                transition: transform 0.2s;
            }
            
            .clickable-image:hover {
                transform: scale(1.02);
                box-shadow: 0 4px 12px rgba(0,0,0,0.15);
            }
        </style>
    """


def _chinese_number_to_int(chinese_num: str) -> int:
    """将中文数字转换为整数，用于排序"""
    chinese_to_num = {
        '零': 0, '一': 1, '二': 2, '三': 3, '四': 4, '五': 5, '六': 6, '七': 7, '八': 8, '九': 9,
        '十': 10, '十一': 11, '十二': 12, '十三': 13, '十四': 14, '十五': 15, '十六': 16,
        '十七': 17, '十八': 18, '十九': 19, '二十': 20, '二十一': 21, '二十二': 22,
        '二十三': 23, '二十四': 24, '二十五': 25, '二十六': 26, '二十七': 27, '二十八': 28,
        '二十九': 29, '三十': 30, '三十一': 31, '三十二': 32, '三十三': 33, '三十四': 34, '三十五': 35
    }
    return chinese_to_num.get(chinese_num, 999)


def _sort_chapters_by_number(chapters: Dict) -> List:
    """按章节编号排序"""
    def get_sort_key(chapter_name: str) -> int:
        # 提取章节编号（如"一、xxx"中的"一"）
        match = re.match(r'^([\u4e00-\u9fa5零一二三四五六七八九十百千万]+)、', chapter_name)
        if match:
            return _chinese_number_to_int(match.group(1))
        return 999
    
    return sorted(chapters.items(), key=lambda x: get_sort_key(x[0]))


def _sort_nodes_by_number(nodes: List[Dict]) -> List[Dict]:
    """按节点序号排序（同一章节内），序号非数字时保持相对顺序"""
    def get_sort_key(item: Dict) -> int:
        num = str(item.get('num', '')).strip()
        return int(num) if num.isdigit() else 999

    return sorted(nodes, key=get_sort_key)


def generate_html_page_summary(page_path: str, result: Dict, page_old_html: str = "", page_new_html: str = "") -> str:
    """生成单个页面的HTML内容（优化版，支持图片和完整内容）"""
    output = []
    page_id = page_path.replace('\\', '_').replace('/', '_').replace(':', '_')
    
    output.append(f'        <div class="page-section" id="{page_id}">')
    output.append(f'            <h2 class="page-title">{page_path}</h2>')
    
    if 'node_results' in result:
        node_results = result['node_results']
        
        # 新增章节
        if node_results.get('chapter_added'):
            output.append('            <div class="section-title section-chapter">新增章节</div>')
            for chapter in node_results['chapter_added']:
                output.append(f'            <div class="chapter-group">')
                # 如果有原始HTML内容，直接显示它（移除冗余的章节标签）
                if chapter.get('html'):
                    output.append(f'                <div class="chapter-html-content new-node-html">')
                    output.append(f'                    {chapter["html"]}')
                    output.append(f'                </div>')
                output.append('            </div>')
        
        # 删除章节
        if node_results.get('chapter_removed'):
            output.append('            <div class="section-title section-removed">删除章节</div>')
            for chapter in node_results['chapter_removed']:
                output.append(f'            <div class="chapter-group">')
                output.append(f'                <div class="chapter-label">删除章节：{chapter["num"]}、{chapter["name"]}</div>')
                if chapter.get('html'):
                    output.append(f'                <div class="chapter-html-content old-node-html">')
                    output.append(f'                    {chapter["html"]}')
                    output.append(f'                </div>')
                output.append('            </div>')
        
        # 章节重命名
        if node_results.get('chapter_renamed'):
            output.append('            <div class="section-title section-modified">章节重命名</div>')
            output.append('            <div class="content-list">')
            for rename in node_results['chapter_renamed']:
                output.append(f'                <div><span class="old-text">" {rename["old"]} "</span><span class="arrow">→</span><span class="new-text">" {rename["new"]} "</span></div>')
            output.append('            </div>')
        
        # 新增节点（按章节编号排序，每个章节只显示一个列表）
        if node_results.get('node_added'):
            grouped_added = defaultdict(list)
            for node in node_results['node_added']:
                grouped_added[node['chapter']].append(node)
            
            output.append('            <div class="section-title section-added">新增节点</div>')
            # 按章节编号排序
            for chapter, nodes in _sort_chapters_by_number(grouped_added):
                output.append(f'            <div class="chapter-group">')
                output.append(f'                <div class="chapter-label">所属章节：{chapter}</div>')
                # 显示所有节点的HTML内容（移除冗余的节点列表）
                # 同一章节内按节点序号排序，避免集合遍历顺序导致输出的节点顺序不确定
                for node in _sort_nodes_by_number(nodes):
                    if node.get('html'):
                        output.append(f'                <div class="node-html-content new-node-html">')
                        output.append(f'                    {node["html"]}')
                        output.append(f'                </div>')
                output.append('            </div>')
        
        # 删除节点（按章节编号排序，每个章节只显示一个列表）
        if node_results.get('node_removed'):
            grouped_removed = defaultdict(list)
            for node in node_results['node_removed']:
                grouped_removed[node['chapter']].append(node)
            
            output.append('            <div class="section-title section-removed">删除节点</div>')
            for chapter, nodes in _sort_chapters_by_number(grouped_removed):
                nodes = _sort_nodes_by_number(nodes)
                output.append(f'            <div class="chapter-group">')
                output.append(f'                <div class="chapter-label">所属章节：{chapter}</div>')
                output.append('                <div class="content-list">')
                for node in nodes:
                    output.append(f'                    <div class="old-text">{node["num"]}. {node["name"]}</div>')
                output.append('                </div>')
                for node in nodes:
                    if node.get('html'):
                        output.append(f'                <div class="node-html-content old-node-html">')
                        output.append(f'                    {node["html"]}')
                        output.append(f'                </div>')
                output.append('            </div>')
        
        # 节点调整（按章节编号排序）
        if node_results.get('node_reindexed'):
            grouped = _group_node_reindexed_by_chapter(node_results['node_reindexed'])
            
            output.append('            <div class="section-title section-adjusted">节点调整</div>')
            for chapter, items in _sort_chapters_by_number(grouped):
                items = sorted(items, key=lambda i: int(i['new_num']) if str(i['new_num']).isdigit() else 999)
                output.append(f'            <div class="chapter-group">')
                output.append(f'                <div class="chapter-label">所属章节：{chapter}</div>')
                output.append('                <div class="content-list">')
                for item in items:
                    output.append(f'                    <div><span class="old-text">" {item["old"]} "</span><span class="arrow">→</span><span class="new-text">" {item["new"]} "</span></div>')
                output.append('                </div>')
                output.append('            </div>')
    
    else:
        # 普通页面 - 使用多个<ul>列表，每个类型一个，标签命名与先前一致
        # 处理表格行内容
        table_rows_added = []
        table_rows_removed = []
        other_added = []
        other_removed = []
        
        for item in result.get('added', []):
            if item.startswith('[表格HTML]'):
                # 完整表格HTML，直接嵌入到content-list中
                other_added.append(item.replace('[表格HTML]', '').strip())
            elif item.startswith('[表格行HTML]'):
                table_rows_added.append({'type': 'html', 'content': item.replace('[表格行HTML]', '').strip()})
            elif item.startswith('[表格行]'):
                table_rows_added.append({'type': 'text', 'content': item.replace('[表格行]', '').strip()})
            else:
                other_added.append(item)
        
        for item in result.get('removed', []):
            if item.startswith('[表格HTML]'):
                # 完整表格HTML，直接嵌入到content-list中
                other_removed.append(item.replace('[表格HTML]', '').strip())
            elif item.startswith('[表格行HTML]'):
                table_rows_removed.append({'type': 'html', 'content': item.replace('[表格行HTML]', '').strip()})
            elif item.startswith('[表格行]'):
                table_rows_removed.append({'type': 'text', 'content': item.replace('[表格行]', '').strip()})
            else:
                other_removed.append(item)
        
        # 新增内容（包括表格）
        if other_added or table_rows_added:
            output.append('            <div class="section-title section-added">新增内容</div>')
            output.append('            <div class="content-list">')
            for item in other_added:
                if item.startswith('[图片]'):
                    img_info = item.replace('[图片]', '').strip()
                    if img_info.startswith('<img'):
                        output.append(f'                <div style="margin:10px 0;">{img_info}</div>')
                    else:
                        if '|' in img_info:
                            img_filename, img_src = img_info.split('|', 1)
                        else:
                            img_filename = img_info
                            img_src = ''
                        output.append(f'                <div style="margin:10px 0;"><img src="{img_src}" alt="{img_filename}" class="image-inline" title="{img_filename}" style="max-width:600px;height:auto;border-radius:6px;border:1px solid #e2e8f0;"></div>')
                else:
                    output.append(f'                <div>{item}</div>')
            
            # 将所有表格行合并到一个表格中
            if table_rows_added:
                output.append('                <div><table border="1" cellspacing="0" style="border-collapse: collapse;">')
                for row in table_rows_added[:10]:
                    if row['type'] == 'html':
                        output.append(f'{row["content"]}')
                    else:
                        cells = row['content'].split('|')
                        output.append('<tr>')
                        for cell in cells:
                            output.append(f'<td>{cell.strip()}</td>')
                        output.append('</tr>')
                output.append('</table></div>')
            output.append('            </div>')
        
        # 删除内容（包括表格）
        if other_removed or table_rows_removed:
            output.append('            <div class="section-title section-removed">删除内容</div>')
            output.append('            <div class="content-list">')
            for item in other_removed:
                if item.startswith('[图片]'):
                    img_info = item.replace('[图片]', '').strip()
                    if img_info.startswith('<img'):
                        output.append(f'                <div style="margin:10px 0;"><span class="old-text">{img_info}</span></div>')
                    else:
                        if '|' in img_info:
                            img_filename, img_src = img_info.split('|', 1)
                        else:
                            img_filename = img_info
                            img_src = ''
                        output.append(f'                <div style="margin:10px 0;"><span class="old-text"><img src="{img_src}" alt="{img_filename}" class="image-inline" title="{img_filename}" style="max-width:600px;height:auto;border-radius:6px;border:1px solid #e2e8f0;"></span></div>')
                else:
                    output.append(f'                <div><span class="old-text">{item}</span></div>')
            
            # 将所有表格行合并到一个表格中
            if table_rows_removed:
                output.append('                <div><table border="1" cellspacing="0" style="border-collapse: collapse;">')
                for row in table_rows_removed[:10]:
                    if row['type'] == 'html':
                        output.append(f'{row["content"]}')
                    else:
                        cells = row['content'].split('|')
                        output.append('<tr>')
                        for cell in cells:
                            output.append(f'<td><span class="old-text">{cell.strip()}</span></td>')
                        output.append('</tr>')
                output.append('</table></div>')
            output.append('            </div>')
        
        # 修改内容
        if result.get('modified'):
            output.append('            <div class="section-title section-modified">修改内容</div>')
            output.append('            <div class="content-list">')
            for old, new in result['modified']:
                if old == new:
                    continue
                output.append(f'                <div><span class="old-text">" {old} "</span><span class="arrow">→</span><span class="new-text">" {new} "</span></div>')
            output.append('            </div>')
        
        # 调整内容
        if result.get('adjusted'):
            output.append('            <div class="section-title section-adjusted">调整内容</div>')
            output.append('            <div class="content-list">')
            for item in result['adjusted']:
                output.append(f'                <div>{item}</div>')
            output.append('            </div>')
    
    output.append('        </div>')
    
    return '\n'.join(output)


def parse_directory_file(directory_path: str) -> List[Dict]:
    """从目录链接提取结果文件中解析完整目录结构"""
    toc = []
    
    if not os.path.exists(directory_path):
        print(f"警告：目录文件不存在: {directory_path}")
        return toc
    
    try:
        with open(directory_path, 'r', encoding='utf-8') as f:
            lines = f.readlines()
        
        nodes = []
        for line in lines:
            line = line.rstrip('\n')
            # 跳过空行和链接行
            if not line.strip() or line.strip().startswith('链接:') or line.strip().startswith('页面ID:'):
                continue
            # 跳过分隔线
            if line.startswith('='):
                continue
            # 跳过标题行
            if '总计' in line or '提取完成' in line or '目录链接提取结果' in line:
                continue
            
            # 匹配带缩进的目录行（格式：数字. 缩进 标题）
            match = re.match(r'^\s*(\d+)\.\s+(.+)', line)
            if match:
                # 获取完整匹配后的剩余部分（包含标题前的空格）
                after_number = line[match.end(1)+1:]  # 跳过数字和点
                # 计算标题前的空格数量
                title_start = after_number.lstrip()
                title_spaces = len(after_number) - len(title_start)
                title = match.group(2).strip()
                
                # 根据标题前的空格数量判断层级（每级缩进2个空格）
                level = 1
                if title_spaces >= 10:
                    level = 6
                elif title_spaces >= 8:
                    level = 5
                elif title_spaces >= 6:
                    level = 4
                elif title_spaces >= 4:
                    level = 3
                elif title_spaces >= 2:
                    level = 2
                else:
                    level = 1
                
                nodes.append({'text': title, 'level': level})
        
        # 构建树形结构
        if nodes:
            stack = []
            for node in nodes:
                level = node['level']
                text = node['text']
                
                while stack and stack[-1]['level'] >= level:
                    stack.pop()
                
                new_node = {'text': text, 'level': level, 'children': []}
                
                if stack:
                    stack[-1]['children'].append(new_node)
                else:
                    toc.append(new_node)
                
                stack.append(new_node)
        
    except Exception as e:
        print(f"解析目录文件错误: {e}")
    
    return toc


def parse_main_guide_toc(main_guide_path: str) -> List[Dict]:
    """从主指南HTML文件中解析目录结构（备用）"""
    toc = []
    
    # 优先从目录链接提取结果文件中读取（路径由外部配置或对比版本自动决定）
    directory_file_path = DIRECTORY_TXT_PATH
    if os.path.exists(directory_file_path):
        print(f"正在从目录文件读取目录结构: {directory_file_path}")
        return parse_directory_file(directory_file_path)
    
    if not os.path.exists(main_guide_path):
        print(f"警告：主指南文件不存在: {main_guide_path}")
        return toc
    
    try:
        # 尝试多种编码读取文件
        content = ""
        encodings = ['utf-8', 'gbk', 'gb2312', 'cp1252']
        for encoding in encodings:
            try:
                with open(main_guide_path, 'r', encoding=encoding) as f:
                    content = f.read()
                    # 验证是否正确解码（检查是否有乱码特征）
                    if '�' not in content:
                        break
            except:
                continue
        
        from bs4 import BeautifulSoup
        soup = BeautifulSoup(content, 'html.parser')
        
        headings = []
        for tag in soup.find_all(['h1', 'h2', 'h3', 'h4']):
            level = int(tag.name[1])
            text = tag.get_text().strip()
            if text and text != 'TOC':
                headings.append({'level': level, 'text': text})
        
        if headings:
            stack = []
            for heading in headings:
                level = heading['level']
                text = heading['text']
                
                while stack and stack[-1]['level'] >= level:
                    stack.pop()
                
                node = {'text': text, 'level': level, 'children': []}
                
                if stack:
                    stack[-1]['children'].append(node)
                else:
                    toc.append(node)
                
                stack.append(node)
        
    except Exception as e:
        print(f"解析主指南文件错误: {e}")
    
    return toc


def generate_sidebar_toc(toc: List[Dict], results: Dict, new_pages: List[str] = None) -> str:
    """生成侧边栏目录HTML，参考目录风格_侧边栏版.html的实现"""
    output = []
    new_pages = new_pages or []
    
    def extract_title(text: str) -> str:
        """从标题中提取实际标题文本（去除编号）"""
        text = re.sub(r'^[\d\.、]+\s*', '', text.strip())
        return text
    
    def normalize_path(path: str) -> str:
        """标准化路径格式：将反斜杠替换为正斜杠"""
        return path.replace('\\', '/')
    
    def check_page_exists(full_path: str, results: Dict, new_pages: List[str]) -> bool:
        """检查页面是否存在于结果中（包括有变化的页面和新增页面）"""
        normalized_full_path = normalize_path(full_path)
        
        # 检查是否在有变化的页面中（精确匹配完整路径，两边都转换为正斜杠）
        for page_path in results.keys():
            normalized_page_path = normalize_path(page_path)
            if normalized_full_path == normalized_page_path:
                return True
        
        # 检查是否在新增页面中（精确匹配完整路径，两边都转换为正斜杠）
        for page_path in new_pages:
            normalized_page_path = normalize_path(page_path)
            if normalized_full_path == normalized_page_path:
                return True
        
        return False
    
    def check_page_changed(full_path: str, results: Dict, new_pages: List[str]) -> bool:
        """检查页面是否有变化（包括新增页面）"""
        return check_page_exists(full_path, results, new_pages)
    
    def check_children_changed(node: Dict, results: Dict, new_pages: List[str], parent_path: str = "") -> bool:
        """检查子节点是否有变化（不包括当前节点）"""
        for child in node.get('children', []):
            child_full_path = f"{parent_path}\\{child['text']}" if parent_path else child['text']
            if check_page_changed(child_full_path, results, new_pages):
                return True
            if check_children_changed(child, results, new_pages, child_full_path):
                return True
        return False
    
    def build_toc(nodes, indent=0, parent_path="", depth=1):
        for node in nodes:
            # 构建完整路径（用于生成ID）
            if parent_path:
                full_path = f"{parent_path}\\{node['text']}"
            else:
                full_path = node['text']
            page_id = full_path.replace('\\', '_').replace('/', '_').replace(':', '_').replace(' ', '_')
            
            # 检查当前节点是否有变化
            is_changed = check_page_changed(full_path, results, new_pages)
            # 检查子节点是否有变化（不包括当前节点）
            has_changed_child = check_children_changed(node, results, new_pages, full_path)
            # 检查页面是否存在于结果中
            page_exists = check_page_exists(full_path, results, new_pages)
            
            has_children = len(node.get('children', [])) > 0
            
            # 确定li的class（包含层级深度）
            li_classes = ['tree-item', f'toc-depth-{depth}']
            if has_children:
                li_classes.append('parent')
            else:
                li_classes.append('child')
                li_classes.append('last-level')
            if is_changed:
                li_classes.append('changed')
            
            li_class_str = ' '.join(li_classes)
            output.append(f'{"    " * indent}<li class="{li_class_str}">')
            
            # 添加绿色圆点标记（父级目录有变化子节点时显示）
            dot_mark = '<span class="change-dot">·</span>' if (has_children and has_changed_child) else ''
            
            # 构建链接
            if page_exists:
                link_attr = f'href="#{page_id}"'
            else:
                link_attr = 'href="javascript:void(0);"'
            
            # 构建链接class和内联样式
            link_classes = []
            link_style = ''
            if is_changed:
                link_classes.append('changed-page')
            link_class_str = f' class="{" ".join(link_classes)}"' if link_classes else ''
            
            output.append(f'{"    " * (indent + 1)}<a {link_attr}{link_class_str}{link_style}>{node["text"]}{dot_mark}</a>')
            
            # 如果有子节点，添加子目录（默认折叠）
            if node['children']:
                output.append(f'{"    " * (indent + 1)}<ul class="children">')
                build_toc(node['children'], indent + 2, full_path, depth + 1)
                output.append(f'{"    " * (indent + 1)}</ul>')
            
            output.append(f'{"    " * indent}</li>')
    
    output.append('<ul class="directory-tree">')
    build_toc(toc, 1)
    output.append('</ul>')
    
    return '\n'.join(output)


OFFICIAL_SITE_ORIGIN = "https://act.mihoyo.com"


def absolutize_relative_links(html: str) -> str:
    """把根相对链接（如 /ys/ugc/tutorial//detail/xxx）补全为官方原链接。

    抓取到的 content.html 中带有以 / 开头的站内链接，报告从本地磁盘打开时会被
    解析成 file:///ys/...，因此在写报告前统一补全为官网域名。页内锚点（#...）
    与 javascript: 链接不以 / 开头，不会被改动。
    """
    if not html:
        return html

    def _repl(match: "re.Match") -> str:
        attr, quote, url = match.group(1), match.group(2), match.group(3)
        if url.startswith("//"):
            return f"{attr}={quote}https:{url}{quote}"
        return f"{attr}={quote}{OFFICIAL_SITE_ORIGIN}{url}{quote}"

    return re.sub(r'''\b(href|src)=(["'])(/[^"']*)\2''', _repl, html)


def generate_html_output(results: Dict, new_pages: List[str], 
                        output_file: str, old_version: str, new_version: str):
    """生成HTML输出文件"""
    html_content = []
    
    toc = parse_main_guide_toc(MAIN_GUIDE_PATH)
    sidebar_toc_html = generate_sidebar_toc(toc, results, new_pages)
    current_time = datetime.now().strftime('%Y年%m月%d日 %H:%M:%S')
    
    html_content.append("""<!DOCTYPE html>
<html lang="zh-CN">
<head>
    <meta charset="UTF-8">
    <meta name="viewport" content="width=device-width, initial-scale=1.0">
    <title>更新日志对比报告</title>""")
    
    html_content.append(generate_html_style())
    
    html_content.append("""    <script>
        function toggleSidebar() {
            var sidebar = document.getElementById('sidebar');
            var toggle = document.getElementById('sidebar-toggle');
            sidebar.classList.toggle('open');
            toggle.classList.toggle('open');
        }
        
        // 目录展开/折叠功能 - 参考目录风格_侧边栏版.html
        document.addEventListener('DOMContentLoaded', function() {
            // 父级目录点击展开/折叠
            var parents = document.querySelectorAll('.tree-item.parent');
            parents.forEach(function(parent) {
                var link = parent.querySelector('a');
                if (link) {
                    link.addEventListener('click', function(e) {
                        // 如果没有href或href是javascript:void(0)，阻止默认行为
                        if (!link.getAttribute('href') || link.getAttribute('href') === 'javascript:void(0);') {
                            e.preventDefault();
                        }
                        // 切换展开状态
                        parent.classList.toggle('expanded');
                        var children = parent.querySelector('.children');
                        if (children) {
                            children.classList.toggle('show');
                        }
                    });
                }
            });
        });
        
        // 图片点击放大功能
        function setupImageClick() {
            var modal = document.getElementById('imageModal');
            var modalImg = document.getElementById('modalImage');
            var captionText = document.getElementById('modalCaption');
            
            // 创建模态框
            if (!modal) {
                var modalDiv = document.createElement('div');
                modalDiv.id = 'imageModal';
                modalDiv.className = 'image-modal';
                modalDiv.innerHTML = '<span class="image-modal-close" onclick="closeImageModal()">&times;</span><img class="image-modal-content" id="modalImage"><div class="image-modal-caption" id="modalCaption"></div>';
                document.body.appendChild(modalDiv);
                modal = modalDiv;
                modalImg = document.getElementById('modalImage');
                captionText = document.getElementById('modalCaption');
                
                // 点击模态框背景关闭
                modal.addEventListener('click', function(e) {
                    if (e.target === modal) {
                        closeImageModal();
                    }
                });
                
                // ESC键关闭
                document.addEventListener('keydown', function(e) {
                    if (e.key === 'Escape' && modal.style.display === 'block') {
                        closeImageModal();
                    }
                });
            }
            
            // 为所有图片添加点击事件
            var images = document.querySelectorAll('img');
            images.forEach(function(img) {
                img.style.cursor = 'pointer';
                img.addEventListener('click', function() {
                    modal.style.display = 'block';
                    modalImg.src = this.src;
                    captionText.innerHTML = this.alt || this.title || '图片预览';
                    document.body.style.overflow = 'hidden';
                });
            });
        }
        
        function closeImageModal() {
            var modal = document.getElementById('imageModal');
            if (modal) {
                modal.style.display = 'none';
                document.body.style.overflow = 'auto';
            }
        }
        
        // 页面加载完成后初始化
        document.addEventListener('DOMContentLoaded', function() {
            setupImageClick();
        });
    </script>
</head>
<body>
    <button id="sidebar-toggle" class="sidebar-toggle" onclick="toggleSidebar()">
        <span>目录</span>
    </button>
    
    <div id="sidebar" class="sidebar">
        <div class="sidebar-header">
            <h2>更新日志对比</h2>
            <p>版本: """ + old_version + """ → """ + new_version + """</p>
        </div>
        <div class="sidebar-toc">
            """ + sidebar_toc_html + """
        </div>
    </div>
    
    <div class="main-content">
        <div class="header">
            <h1>更新日志对比报告</h1>
            <p>版本对比: """ + old_version + """ → """ + new_version + """</p>
            <p>生成时间: """ + current_time + """</p>
        </div>""")
    
    total_added = sum(len(r.get('added', [])) for r in results.values() if isinstance(r, dict) and 'node_results' not in r)
    total_removed = sum(len(r.get('removed', [])) for r in results.values() if isinstance(r, dict) and 'node_results' not in r)
    total_modified = sum(len(r.get('modified', [])) for r in results.values() if isinstance(r, dict) and 'node_results' not in r)
    total_adjusted = sum(len(r.get('adjusted', [])) for r in results.values() if isinstance(r, dict) and 'node_results' not in r)
    
    node_page_count = sum(1 for r in results.values() if isinstance(r, dict) and 'node_results' in r)
    normal_page_count = len(results) - node_page_count
    
    html_content.append("""        <div class="stats-box">
            <div class="stat-item"><div class="stat-value">{}</div><div class="stat-label">有变化的页面</div></div>
            <div class="stat-item"><div class="stat-value">{}</div><div class="stat-label">节点页面</div></div>
            <div class="stat-item"><div class="stat-value">{}</div><div class="stat-label">普通页面</div></div>
            <div class="stat-item"><div class="stat-value">{}</div><div class="stat-label">新增页面</div></div>
            <div class="stat-item"><div class="stat-value">{}</div><div class="stat-label">新增内容</div></div>
            <div class="stat-item"><div class="stat-value">{}</div><div class="stat-label">删除内容</div></div>
            <div class="stat-item"><div class="stat-value">{}</div><div class="stat-label">修改内容</div></div>
            <div class="stat-item"><div class="stat-value">{}</div><div class="stat-label">调整内容</div></div>
        </div>""".format(len(results), node_page_count, normal_page_count, len(new_pages), 
                        total_added, total_removed, total_modified, total_adjusted))
    
    for page_path in sorted(results.keys()):
        result = results[page_path]
        old_html = result.get('old_html', '')
        new_html = result.get('new_html', '')
        html_content.append(generate_html_page_summary(page_path, result, old_html, new_html))
    
    if new_pages:
        html_content.append("""        <div class="page-section">
            <h2 class="page-title">新增页面</h2>
            <ul class="content-list">""")
        for page in new_pages:
            html_content.append(f'            <li>{page}</li>')
        html_content.append("""            </ul>
        </div>""")
    
    html_content.append("""    </div>
</body>
</html>""")
    
    # 确保正确处理UTF-8编码
    # 相对链接统一补全为官方原链接，避免报告在本地打开时指向 file:///
    final_html = absolutize_relative_links('\n'.join(html_content))
    with open(output_file, 'w', encoding='utf-8-sig') as f:
        f.write(final_html)


def generate_txt_output(results: Dict, new_pages: List[str], 
                        output_file: str, old_version: str, new_version: str):
    """生成TXT输出文件（优化版）"""
    with open(output_file, 'w', encoding='utf-8') as f:
        f.write(f"======更新日志 ({old_version} → {new_version})======\n")
        f.write(f"生成时间: {datetime.now().strftime('%Y-%m-%d %H:%M:%S')}\n\n")
        
        for page_path in sorted(results.keys()):
            result = results[page_path]
            
            if 'node_results' in result:
                node_results = result['node_results']
                
                has_changes = any([
                    node_results.get('chapter_added'),
                    node_results.get('chapter_removed'),
                    node_results.get('chapter_renamed'),
                    node_results.get('node_added'),
                    node_results.get('node_removed'),
                    node_results.get('node_reindexed')
                ])
                
                if not has_changes:
                    continue
                
                f.write(f"======{page_path}======\n")
                
                if node_results.get('chapter_added'):
                    f.write("【新增章节】\n")
                    for chapter in node_results['chapter_added']:
                        f.write(f" - {chapter['num']}、{chapter['name']}\n")
                        if chapter['nodes']:
                            for node in chapter['nodes']:
                                f.write(f"   └─ {node['num']}. {node['name']}\n")
                    f.write("\n")
                
                if node_results.get('chapter_removed'):
                    f.write("【删除章节】\n")
                    for chapter in node_results['chapter_removed']:
                        f.write(f" - {chapter['num']}、{chapter['name']}\n")
                    f.write("\n")
                
                if node_results.get('chapter_renamed'):
                    f.write("【章节重命名】\n")
                    for rename in node_results['chapter_renamed']:
                        f.write(f' - "{rename["old"]}" → "{rename["new"]}"\n')
                    f.write("\n")
                
                # 新增节点（按章节分组）
                if node_results.get('node_added'):
                    grouped = defaultdict(list)
                    for node in node_results['node_added']:
                        grouped[node['chapter']].append(node)
                    
                    f.write("【新增节点】\n")
                    for chapter, nodes in grouped.items():
                        f.write(f" 所属章节: {chapter}\n")
                        for node in nodes:
                            f.write(f'   "{node["num"]}. {node["name"]}"\n')
                            if node.get('content'):
                                # 显示节点内容摘要
                                content_lines = node['content'].split('\n')
                                for line in content_lines[:5]:  # 只显示前5行
                                    if line.strip():
                                        f.write(f'      {line.strip()}\n')
                    f.write("\n")
                
                # 删除节点（按章节分组）
                if node_results.get('node_removed'):
                    grouped = defaultdict(list)
                    for node in node_results['node_removed']:
                        grouped[node['chapter']].append(node)
                    
                    f.write("【删除节点】\n")
                    for chapter, nodes in grouped.items():
                        f.write(f" 所属章节: {chapter}\n")
                        for node in nodes:
                            f.write(f'   "{node["num"]}. {node["name"]}"\n')
                    f.write("\n")
                
                # 节点调整（按章节分组）
                if node_results.get('node_reindexed'):
                    grouped = _group_node_reindexed_by_chapter(node_results['node_reindexed'])
                    
                    f.write("【节点调整】\n")
                    for chapter, items in sorted(grouped.items()):
                        f.write(f" 所属章节: {chapter}\n")
                        for item in items:
                            f.write(f'   "{item["old"]}" → "{item["new"]}"\n')
                    f.write("\n")
            
            else:
                has_changes = any([result.get('added'), result.get('removed'), 
                                  result.get('modified'), result.get('adjusted')])
                
                if not has_changes:
                    continue
                
                f.write(f"======{page_path}======\n")
                
                if result.get('added'):
                    f.write("【新增内容】\n")
                    for item in result['added']:
                        f.write(f" - {item}\n")
                    f.write("\n")
                
                if result.get('removed'):
                    f.write("【删除内容】\n")
                    for item in result['removed']:
                        f.write(f" - {item}\n")
                    f.write("\n")
                
                if result.get('modified'):
                    f.write("【修改内容】\n")
                    for old, new in result['modified']:
                        if old == new:
                            continue
                        f.write(f' - "{old}" → "{new}"\n')
                    f.write("\n")
                
                if result.get('adjusted'):
                    f.write("【调整内容】\n")
                    for item in result['adjusted']:
                        f.write(f" - {item}\n")
                    f.write("\n")
        
        if new_pages:
            f.write("======新增页面======\n")
            for page in new_pages:
                f.write(f" - {page}\n")


def main():
    global MAIN_GUIDE_PATH, DIRECTORY_TXT_PATH

    # 1. 解析命令行参数与外部 JSON 配置：要对比的两个版本、相关路径均由配置文件决定
    config_path, positional_args = parse_cli_args(sys.argv[1:])
    config = load_compare_config(config_path)

    if config:
        apply_compare_config(config)

    init_log()
    log("=" * 60)
    log("HTML文档对比工具 - 优化输出版 v8")
    log("=" * 60)

    if config:
        log(f"配置文件: {config['config_path']}（默认版本 {config['old_version']} → {config['new_version']}）")
    else:
        log(f"未读取到配置文件，使用脚本默认版本 {DEFAULT_OLD_VERSION} → {DEFAULT_NEW_VERSION}")

    os.makedirs(OUTPUT_PATH, exist_ok=True)
    
    page_folders = []
    for root, dirs, files in os.walk(BASE_PATH):
        html_files = [f for f in files if f.endswith('_content_原始.html')]
        if html_files:
            page_folders.append(root)
    
    print(f"\n发现 {len(page_folders)} 个页面文件夹")
    log(f"发现 {len(page_folders)} 个页面文件夹")
    
    node_pages = [f for f in page_folders if is_node_page(f)]
    print(f"识别到 {len(node_pages)} 个节点页面")
    log(f"识别到 {len(node_pages)} 个节点页面")
    
    default_old_version = config['old_version'] if config else DEFAULT_OLD_VERSION
    default_new_version = config['new_version'] if config else DEFAULT_NEW_VERSION

    print("\n请选择对比模式:")
    print(f"  1. 自动对比（{default_old_version} → {default_new_version}，版本取自配置文件）")
    print("  2. 手动选择每个页面的对比版本")
    print(f"  3. 批量指定版本（默认取配置文件：{default_old_version} → {default_new_version}）")
    
    if positional_args:
        choice = positional_args[0]
        print(f"命令行参数选择: {choice}")
    else:
        try:
            choice = input("请输入选择 (1/2/3): ").strip()
        except EOFError:
            print("使用默认模式1")
            choice = '1'
    
    results = {}
    old_version_name = default_old_version
    new_version_name = default_new_version
    
    if choice == '1':
        log(f"自动对比模式：{old_version_name} → {new_version_name}")
    elif choice == '3':
        cli_versions = positional_args[1:]
        if len(cli_versions) >= 2:
            old_version_name = cli_versions[0]
            new_version_name = cli_versions[1]
            log(f"批量指定版本模式（命令行参数）：{old_version_name} → {new_version_name}")
        elif config:
            log(f"批量指定版本模式（配置文件）：{old_version_name} → {new_version_name}")
        else:
            try:
                old_version_name = input("请输入旧版本名称（如：月之六）: ").strip()
                new_version_name = input("请输入新版本名称（如：月之七）: ").strip()
            except EOFError:
                print(f"未输入，使用默认版本：{old_version_name} → {new_version_name}")
            log(f"批量指定版本模式：{old_version_name} → {new_version_name}")
    else:
        log(f"手动选择模式（报告版本名暂时使用默认值：{old_version_name} → {new_version_name}）")

    # 按版本号定位主指南与目录文件，无需再修改脚本内的版本文件路径
    MAIN_GUIDE_PATH, DIRECTORY_TXT_PATH = resolve_version_sources(old_version_name, new_version_name, config)
    log(f"主指南文件: {MAIN_GUIDE_PATH}")
    log(f"目录文件: {DIRECTORY_TXT_PATH}")
    
    for folder in page_folders:
        version_files = find_version_files(folder)
        if len(version_files) < 2:
            continue
        
        rel_path = os.path.relpath(folder, BASE_PATH)
        
        if choice == '1':
            old_file, new_file = match_version_files(version_files, old_version_name, new_version_name)
            
            if not old_file or not new_file:
                continue
            
        elif choice == '2':
            print(f"\n处理: {rel_path}")
            for i, f in enumerate(version_files, 1):
                print(f"  {i}. {f.replace('_content_原始.html', '')}")
            
            try:
                old_idx = int(input("选择被对比文件（旧版本）序号: ")) - 1
                new_idx = int(input("选择对比文件（新版本）序号: ")) - 1
                old_file = version_files[old_idx]
                new_file = version_files[new_idx]
            except:
                continue
            
            # 版本名取自实际选中的文件，保证更新日志页的版本标记切段正确
            old_version_name = extract_version_from_filename(old_file) or old_version_name
            new_version_name = extract_version_from_filename(new_file) or new_version_name
        elif choice == '3':
            old_file, new_file = match_version_files(version_files, old_version_name, new_version_name)
            
            if not old_file or not new_file:
                continue
        else:
            continue
        
        old_path = os.path.join(folder, old_file)
        new_path = os.path.join(folder, new_file)
        
        if is_node_page(folder):
            print(f"  [节点页面] {rel_path}")
            log(f"处理节点页面: {rel_path}")
            
            old_blocks, old_text, old_images, old_raw_html = parse_html_file(old_path)
            new_blocks, new_text, new_images, new_raw_html = parse_html_file(new_path)
            
            if not old_text or not new_text:
                log(f"节点页面解析失败: {rel_path}")
                continue
            
            node_comparator = NodePageComparator(old_text, new_text, old_images, new_images, 
                                                old_raw_html, new_raw_html)
            node_results = node_comparator.compare()
            
            # 检查节点页面是否真的有变化
            has_node_changes = any([
                node_results.get('chapter_added'),
                node_results.get('chapter_removed'),
                node_results.get('chapter_renamed'),
                node_results.get('node_added'),
                node_results.get('node_removed'),
                node_results.get('node_reindexed'),
                node_results.get('node_modified')
            ])
            
            if has_node_changes:
                results[rel_path] = {
                    'node_results': node_results,
                    'old_html': old_raw_html,
                    'new_html': new_raw_html
                }
                log(f"节点页面有变化: {rel_path}")
            
        else:
            old_blocks, old_text, old_images, old_raw_html = parse_html_file(old_path)
            new_blocks, new_text, new_images, new_raw_html = parse_html_file(new_path)
            
            if not old_blocks or not new_blocks:
                log(f"普通页面解析失败: {rel_path}")
                continue
            
            # 特殊处理更新日志页面
            is_update_log = '更新日志' in rel_path
            
            if is_update_log:
                # 对于更新日志页面，提取新版本下的所有内容作为新增内容
                result = {
                    'added': [],
                    'removed': [],
                    'modified': [],
                    'adjusted': [],
                    'errors': [],
                    'tables': {'added': [], 'removed': [], 'modified': []}
                }
                
                in_new_version = False
                new_version_marker = f'{new_version_name}版本'
                old_version_marker = f'{old_version_name}版本'
                
                for block in new_blocks:
                    content = block.get_normalized_content()
                    if new_version_marker in content:
                        in_new_version = True
                        continue
                    if old_version_marker in content:
                        break
                    if in_new_version and content:
                        # 过滤COMMON_TEMPLATES（但保留paragraph类型）
                        if block.type != 'paragraph' and any(t in content for t in COMMON_TEMPLATES):
                            continue
                        if block.type == 'image' and hasattr(block, 'html_content') and block.html_content:
                            result['added'].append(f"[图片] {block.html_content}")
                        elif block.type == 'table':
                            # 表格优先使用原始HTML内容（包含样式）
                            if hasattr(block, 'raw_html') and block.raw_html:
                                result['added'].append(block.raw_html)
                            else:
                                result['added'].append(content)
                        elif block.type.startswith('heading_'):
                            # 标题块优先使用原始HTML内容（包含格式）
                            if hasattr(block, 'raw_html') and block.raw_html:
                                result['added'].append(block.raw_html)
                            else:
                                result['added'].append(content)
                        elif block.type == 'paragraph':
                            # 段落块优先使用原始HTML内容（包含格式）
                            if hasattr(block, 'html_content') and block.html_content:
                                result['added'].append(block.html_content)
                            elif hasattr(block, 'raw_html') and block.raw_html:
                                result['added'].append(block.raw_html)
                            else:
                                result['added'].append(content)
                        else:
                            result['added'].append(content)
            else:
                comparator = HTMLComparator(old_blocks, new_blocks, rel_path)
                result = comparator.compare()
            
            filtered_result = {
                'added': [a for a in result['added'] if a.strip()],
                'removed': [r for r in result['removed'] if r.strip()],
                'modified': [(o, n) for o, n in result['modified'] if o.strip() and n.strip() and o != n],
                'adjusted': [a for a in result['adjusted'] if a.strip()],
                'old_html': old_raw_html,
                'new_html': new_raw_html
            }
            
            # 检查普通页面是否真的有变化
            has_changes = any([
                filtered_result['added'],
                filtered_result['removed'],
                filtered_result['modified'],
                filtered_result['adjusted']
            ])
            
            if has_changes:
                results[rel_path] = filtered_result
                log(f"普通页面有变化: {rel_path}")
    
    new_pages = find_new_pages(BASE_PATH)
    log(f"发现新增页面: {len(new_pages)} 个")
    
    timestamp = datetime.now().strftime('%Y%m%d_%H%M%S')
    
    txt_file = os.path.join(OUTPUT_PATH, f'对比结果_{timestamp}.txt')
    generate_txt_output(results, new_pages, txt_file, old_version_name, new_version_name)
    log(f"TXT结果文件: {txt_file}")
    
    # 确保HTML输出目录存在
    os.makedirs(HTML_OUTPUT_PATH, exist_ok=True)
    html_file = os.path.join(HTML_OUTPUT_PATH, f'对比结果_{timestamp}.html')
    generate_html_output(results, new_pages, html_file, old_version_name, new_version_name)
    log(f"HTML结果文件: {html_file}")
    
    node_page_count = sum(1 for r in results.values() if isinstance(r, dict) and 'node_results' in r)
    normal_page_count = len(results) - node_page_count
    
    print("\n" + "=" * 60)
    print("对比完成！")
    print(f"  TXT结果文件: {txt_file}")
    print(f"  HTML结果文件: {html_file}")
    print(f"  有变化的页面: {len(results)} 个")
    print(f"    - 节点页面: {node_page_count} 个")
    print(f"    - 普通页面: {normal_page_count} 个")
    print(f"  新增页面: {len(new_pages)} 个")
    print("=" * 60)
    
    log("=" * 60)
    log("对比完成！")
    log(f"  有变化的页面: {len(results)} 个")
    log(f"    - 节点页面: {node_page_count} 个")
    log(f"    - 普通页面: {normal_page_count} 个")
    log(f"  新增页面: {len(new_pages)} 个")
    log("=" * 60)


if __name__ == '__main__':
    main()
