import os
import re
import gzip
import requests
from pathlib import Path
from bs4 import BeautifulSoup
import time
import logging
from datetime import datetime
from collections import defaultdict

# ==================== 配置区域（基于脚本自身位置，不依赖绝对路径） ====================
# 本脚本位于 更新日志内容对比/综合指南/ 下
SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
PROJECT_ROOT = os.path.dirname(SCRIPT_DIR)
INPUT_FOLDER = SCRIPT_DIR                                          # 指南网页（另存为的 html）所在目录
OUTPUT_BASE_FOLDER = os.path.join(PROJECT_ROOT, "页面内容")          # 多版本页面快照输出根目录
CATALOG_TXT_FILE = os.path.join(INPUT_FOLDER, "目录链接提取结果_带层级.txt")
LOG_FOLDER = os.path.join(INPUT_FOLDER, "运行日志")

# 请求头配置
HEADERS = {
    'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36',
    'Accept': 'text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8',
    'Accept-Language': 'zh-CN,zh;q=0.9,en;q=0.8',
    'Accept-Encoding': 'gzip, deflate, br',
    'Referer': 'https://act.mihoyo.com/'
}

# 内容链接模板
CONTENT_URL_TEMPLATE = "https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/{}/content.html?v=1016&game_biz=hk4eugc_cn&lang=zh-cn"

# 全局变量
VERSION = ""
logger = None


# ==================== 日志初始化 ====================
def init_logger():
    """初始化日志系统"""
    global logger

    Path(LOG_FOLDER).mkdir(parents=True, exist_ok=True)

    timestamp = datetime.now().strftime("%Y%m%d_%H%M%S")
    log_file = os.path.join(LOG_FOLDER, f"run_log_{timestamp}.txt")

    logger = logging.getLogger('GuideDownloader')
    logger.setLevel(logging.INFO)
    logger.handlers.clear()

    file_handler = logging.FileHandler(log_file, encoding='utf-8')
    file_handler.setLevel(logging.INFO)
    file_formatter = logging.Formatter('%(asctime)s | %(levelname)s | %(message)s',
                                       datefmt='%Y-%m-%d %H:%M:%S')
    file_handler.setFormatter(file_formatter)

    console_handler = logging.StreamHandler()
    console_handler.setLevel(logging.INFO)
    console_formatter = logging.Formatter('%(message)s')
    console_handler.setFormatter(console_formatter)

    logger.addHandler(file_handler)
    logger.addHandler(console_handler)

    logger.info(f"日志文件: {log_file}")

    return logger


# ==================== 表格提取函数 ====================
def extract_table_to_simple_text(table_element):
    """将HTML表格转换为简洁的文本表格"""
    if not table_element:
        return ""

    rows = table_element.find_all('tr')
    if not rows:
        return ""

    table_data = []
    max_cols = 0

    for row in rows:
        cells = row.find_all(['th', 'td'])
        row_data = []
        for cell in cells:
            text = cell.get_text(strip=True)
            row_data.append(text if text else "")

            colspan = cell.get('colspan')
            if colspan:
                colspan = int(colspan)
                for _ in range(colspan - 1):
                    row_data.append("")

        if row_data:
            table_data.append(row_data)
            max_cols = max(max_cols, len(row_data))

    for row in table_data:
        while len(row) < max_cols:
            row.append("")

    if not table_data:
        return ""

    col_widths = []
    for col in range(max_cols):
        max_width = 0
        for row in table_data:
            if col < len(row):
                width = sum(2 if '\u4e00' <= c <=
                            '\u9fff' else 1 for c in row[col])
                max_width = max(max_width, width)
        col_widths.append(min(max(max_width + 2, 6), 30))

    lines = []
    for row in table_data:
        row_line = ""
        for col_idx, cell in enumerate(row):
            if col_idx < len(col_widths):
                width = col_widths[col_idx]
                cell_width = sum(2 if '\u4e00' <= c <=
                                 '\u9fff' else 1 for c in cell)
                padding = width - cell_width
                row_line += cell + " " * padding + " "
        lines.append(row_line.rstrip())

    return "\n".join(lines)


# ==================== 内容提取函数 ====================
def extract_text_from_content_html(html_content):
    """从纯内容HTML中提取纯文本内容"""
    if not html_content:
        return "【错误】无法获取页面内容"

    soup = BeautifulSoup(html_content, 'html.parser')

    for script in soup(["script", "style"]):
        script.decompose()

    lines = []
    processed_elements = set()

    for element in soup.find_all():
        if id(element) in processed_elements:
            continue

        if element.get('style') and 'display:none' in element.get('style', ''):
            continue

        tag_name = element.name

        if tag_name in ['h1', 'h2', 'h3', 'h4', 'h5', 'h6']:
            text = element.get_text(strip=True)
            if text:
                lines.append(f"\n{text}")
            processed_elements.add(id(element))

        elif tag_name == 'table':
            table_text = extract_table_to_simple_text(element)
            if table_text:
                lines.append(table_text)
            for descendant in element.find_all():
                processed_elements.add(id(descendant))
            processed_elements.add(id(element))

        elif tag_name == 'ol':
            items = element.find_all('li', recursive=False)
            for idx, li in enumerate(items, 1):
                text = li.get_text(strip=True)
                if text:
                    lines.append(f"{idx}. {text}")
            for descendant in element.find_all():
                processed_elements.add(id(descendant))
            processed_elements.add(id(element))

        elif tag_name == 'ul':
            items = element.find_all('li', recursive=False)
            for li in items:
                text = li.get_text(strip=True)
                if text:
                    lines.append(f"• {text}")
            for descendant in element.find_all():
                processed_elements.add(id(descendant))
            processed_elements.add(id(element))

        elif tag_name == 'dl':
            terms = element.find_all('dt')
            for term in terms:
                term_text = term.get_text(strip=True)
                dd = term.find_next_sibling('dd')
                if dd:
                    dd_text = dd.get_text(strip=True)
                    lines.append(f"{term_text}: {dd_text}")
                else:
                    lines.append(term_text)
            for descendant in element.find_all():
                processed_elements.add(id(descendant))
            processed_elements.add(id(element))

        elif tag_name == 'p':
            if id(element) not in processed_elements:
                has_complex = element.find(['table', 'ul', 'ol', 'dl'])
                if not has_complex:
                    text = element.get_text(strip=True)
                    if text:
                        lines.append(text)
                processed_elements.add(id(element))

        elif tag_name == 'div':
            if id(element) not in processed_elements:
                has_complex = element.find(
                    ['table', 'ul', 'ol', 'dl', 'h1', 'h2', 'h3'])
                if not has_complex:
                    text = element.get_text(strip=True)
                    if text and len(text) > 0 and len(text) < 500:
                        lines.append(text)
                processed_elements.add(id(element))

    result = []
    prev_empty = False
    for line in lines:
        is_empty = line.strip() == ""
        if is_empty and prev_empty:
            continue
        result.append(line)
        prev_empty = is_empty

    return '\n'.join(result).strip()


# ==================== 下载函数 ====================
def download_content_with_correct_encoding(url):
    """下载内容，正确处理gzip压缩和UTF-8编码"""
    try:
        response = requests.get(url, headers=HEADERS, timeout=30)
        response.raise_for_status()

        content_encoding = response.headers.get('Content-Encoding', '')

        if 'gzip' in content_encoding:
            try:
                decompressed_data = gzip.decompress(response.content)
                html_content = decompressed_data.decode('utf-8')
            except gzip.BadGzipFile:
                html_content = response.content.decode('utf-8')
        else:
            html_content = response.content.decode('utf-8')

        return html_content
    except Exception as e:
        logger.error(f"  下载请求失败: {e}")
        return None


def download_raw_content(page_id, output_path):
    """下载原始纯内容文件"""
    url = CONTENT_URL_TEMPLATE.format(page_id)

    try:
        response = requests.get(url, headers=HEADERS, timeout=30)
        response.raise_for_status()

        with open(output_path, 'wb') as f:
            f.write(response.content)

        return True
    except Exception as e:
        logger.error(f"  下载原始文件失败: {e}")
        return False


def download_and_save_content(page_id, title, folder_path):
    """下载并保存两个文件"""
    global VERSION

    url = CONTENT_URL_TEMPLATE.format(page_id)

    raw_file = os.path.join(
        folder_path, f"「{VERSION}」{page_id}_content_原始.html")
    if download_raw_content(page_id, raw_file):
        logger.info(f"    ✓ 原始文件已保存/更新")
    else:
        logger.warning(f"    ✗ 原始文件下载失败")

    html_content = download_content_with_correct_encoding(url)

    if html_content is None:
        txt_file = os.path.join(folder_path, f"「{VERSION}」{page_id}_内容.txt")
        with open(txt_file, 'w', encoding='utf-8') as f:
            f.write(f"下载失败: {title}\n页面ID: {page_id}\nURL: {url}")
        return False

    plain_text = extract_text_from_content_html(html_content)

    txt_file = os.path.join(folder_path, f"「{VERSION}」{page_id}_内容.txt")
    with open(txt_file, 'w', encoding='utf-8') as f:
        f.write(plain_text)

    return True


# ==================== 核心：基于DOM树结构提取目录层级 ====================
def extract_directory_from_html_dom(file_path):
    """
    基于DOM树结构提取目录层级
    使用实际的嵌套关系，而非padding值推断
    """
    items = []
    try:
        with open(file_path, 'r', encoding='utf-8') as f:
            content = f.read()

        soup = BeautifulSoup(content, 'html.parser')

        # 找到左侧导航容器
        nav_container = soup.find('div', class_='tw-w-[274px]')

        if not nav_container:
            # 备用：查找所有详情链接
            all_links = soup.find_all('a', href=re.compile(r'/detail/'))
            for link in all_links:
                text = link.get_text(strip=True)
                href = link.get('href', '')
                if text and href:
                    if href.startswith('/'):
                        href = f"https://act.mihoyo.com{href}"
                    page_id_match = re.search(r'/detail/([a-z0-9]+)', href)
                    page_id = page_id_match.group(1) if page_id_match else None
                    items.append((text, href, 0, page_id))
            return items

        # 递归遍历DOM树，构建层级结构
        def traverse_dom(element, current_level, parent_item=None):
            """递归遍历DOM，提取菜单项"""
            results = []

            # 查找所有直接的菜单项（外层div）
            for div in element.find_all('div', recursive=False):
                # 查找a标签
                a_tag = div.find('a', href=True)
                if a_tag:
                    text = a_tag.get_text(strip=True)
                    href = a_tag.get('href', '')

                    if text and href and '/detail/' in href:
                        if href.startswith('/'):
                            href = f"https://act.mihoyo.com{href}"
                        page_id_match = re.search(r'/detail/([a-z0-9]+)', href)
                        page_id = page_id_match.group(
                            1) if page_id_match else None

                        results.append({
                            'title': text,
                            'url': href,
                            'level': current_level,
                            'page_id': page_id,
                            'element': div
                        })

                # 查找嵌套的子菜单（同级的div）
                # 子菜单通常是通过兄弟div或者内部div实现的
                # 查找当前div后面的div，但仅限于同一父级下的直接子div
                # 注意：子菜单项可能在当前的div内部，也可能在之后

            return results

        # 获取所有直接子div
        direct_children = []
        for child in nav_container.find_all('div', recursive=False):
            direct_children.append(child)

        # 使用栈来构建层级关系
        # 层级规则：通过检查元素的class和style中的padding-left来判断
        # 但更可靠的是使用DOM结构：子菜单在父菜单的div内部

        def extract_with_structure(container):
            """根据实际HTML结构提取层级"""
            items_list = []
            stack = []  # 存储(level, item_dict)

            # 查找所有菜单相关的div
            all_menu_divs = container.find_all(
                'div', class_=re.compile(r'tw-mb-\[4px\]'))

            for div in all_menu_divs:
                a_tag = div.find('a', href=True)
                if not a_tag:
                    continue

                text = a_tag.get_text(strip=True)
                href = a_tag.get('href', '')

                if not text or not href or '/detail/' not in href:
                    continue

                if href.startswith('/'):
                    href = f"https://act.mihoyo.com{href}"

                page_id_match = re.search(r'/detail/([a-z0-9]+)', href)
                page_id = page_id_match.group(1) if page_id_match else None

                # 获取padding-left值来确定层级
                style = div.get('style', '')
                match = re.search(r'padding-left:\s*(\d+)px', style)
                if match:
                    padding = int(match.group(1))
                    # padding值: 30px为一级，42px为二级，54px为三级，66px为四级
                    level = (padding - 30) // 12
                    if level < 0:
                        level = 0
                else:
                    level = 0

                # 根据padding值确定层级
                # 30px -> level 0, 42px -> level 1, 54px -> level 2, 66px -> level 3
                items_list.append({
                    'title': text,
                    'url': href,
                    'level': level,
                    'page_id': page_id
                })

            return items_list

        items_list = extract_with_structure(nav_container)
        return items_list

    except Exception as e:
        logger.error(f"处理文件 {file_path} 时出错: {e}")
        import traceback
        traceback.print_exc()

    return items


def build_title_hierarchy_from_items(items):
    """
    根据提取的层级信息构建完整的标题路径
    使用level值来确定父子关系
    """
    if not items:
        return []

    unique_items = []
    seen_urls = set()

    for item in items:
        if item['url'] not in seen_urls:
            seen_urls.add(item['url'])
            unique_items.append({
                'title': item['title'],
                'url': item['url'],
                'level': item['level'],
                'page_id': item['page_id']
            })

    # 使用栈构建层级路径
    result = []
    stack = []  # 存储(level, title)

    for item in unique_items:
        title = item['title']
        level = item['level']
        url = item['url']
        page_id = item['page_id']

        # 弹出栈中所有层级 >= 当前层级的元素
        while stack and stack[-1][0] >= level:
            stack.pop()

        # 构建完整路径
        hierarchy = [t for _, t in stack] + [title]

        result.append({
            'title': title,
            'url': url,
            'level': level,
            'page_id': page_id,
            'hierarchy': hierarchy
        })

        # 将当前项压入栈
        stack.append((level, title))

    return result


def get_folder_title(folder_name):
    """从文件夹名中提取标题（去除数字序号前缀，如果有的话）"""
    # 匹配 数字_标题 格式
    match = re.match(r'^\d+_(.+)$', folder_name)
    if match:
        return match.group(1)
    return folder_name


def find_existing_folder_by_path(base_folder, hierarchy_path):
    """
    根据层级路径查找已存在的文件夹（不使用数字前缀匹配）
    返回: (完整路径, 是否存在)
    """
    current_path = base_folder

    for title in hierarchy_path:
        safe_title = re.sub(r'[\\/*?:"<>|]', '_', title)
        found = False
        found_path = None

        if not os.path.exists(current_path):
            return None, False

        for folder in Path(current_path).iterdir():
            if folder.is_dir():
                folder_title = get_folder_title(folder.name)
                if folder_title == safe_title:
                    found = True
                    found_path = str(folder)
                    break

        if not found:
            return None, False
        current_path = found_path

    return current_path, True


def create_folder_by_hierarchy(base_folder, hierarchy_path):
    """
    根据层级路径创建文件夹（不添加数字前缀）
    返回: 最终文件夹的完整路径
    """
    current_path = base_folder

    for title in hierarchy_path:
        safe_title = re.sub(r'[\\/*?:"<>|]', '_', title)

        # 在当前路径下查找是否已存在同名文件夹
        existing_folder = None

        if os.path.exists(current_path):
            for folder in Path(current_path).iterdir():
                if folder.is_dir():
                    folder_title = get_folder_title(folder.name)
                    if folder_title == safe_title:
                        existing_folder = str(folder)
                        break

        if existing_folder:
            current_path = existing_folder
            logger.debug(f"    复用: {os.path.basename(current_path)}")
        else:
            # 直接使用标题作为文件夹名，不添加数字前缀
            new_folder_path = os.path.join(current_path, safe_title)
            Path(new_folder_path).mkdir(parents=True, exist_ok=True)
            current_path = new_folder_path
            logger.info(f"    创建: {os.path.basename(current_path)}")

    return current_path


def save_catalog_with_hierarchy(items, output_file):
    """保存带有层级缩进的目录到TXT文件"""
    with open(output_file, 'w', encoding='utf-8') as f:
        f.write("=" * 80 + "\n")
        f.write("原神千星奇域·综合指南 - 目录链接提取结果（基于DOM结构）\n")
        f.write("=" * 80 + "\n\n")
        f.write(f"总计 {len(items)} 个页面\n\n")

        for idx, item in enumerate(items, 1):
            indent = "  " * item['level']
            f.write(f"{idx:3d}. {indent}{item['title']}\n")
            f.write(f"     {indent}链接: {item['url']}\n")
            if item['page_id']:
                f.write(f"     {indent}页面ID: {item['page_id']}\n")
            f.write(f"     {indent}层级路径: {' -> '.join(item['hierarchy'])}\n")
            f.write("\n")

        f.write("=" * 80 + "\n")
        f.write("提取完成\n")

    logger.info(f"目录已保存至: {output_file}")


def create_nested_folders_and_save(items_with_hierarchy, base_output_folder):
    """
    根据目录层级创建嵌套文件夹并保存内容
    """
    total = len(items_with_hierarchy)

    for idx, item in enumerate(items_with_hierarchy, 1):
        title = item['title']
        page_id = item['page_id']
        hierarchy = item['hierarchy']

        if not page_id:
            logger.warning(f"跳过 [{title}] - 无法获取页面ID")
            continue

        logger.info(f"\n[{idx}/{total}] 处理: {title}")
        logger.info(f"  层级: {item['level']}, 完整路径: {' -> '.join(hierarchy)}")

        # 创建文件夹（基于完整标题路径）
        folder_path = create_folder_by_hierarchy(base_output_folder, hierarchy)

        rel_path = os.path.relpath(folder_path, base_output_folder)
        logger.info(f"  目标: {rel_path}")

        # 检查文件状态
        raw_file = os.path.join(
            folder_path, f"「{VERSION}」{page_id}_content_原始.html")
        txt_file = os.path.join(folder_path, f"「{VERSION}」{page_id}_内容.txt")

        raw_exists = os.path.exists(raw_file)
        txt_exists = os.path.exists(txt_file)

        file_status = "更新" if (raw_exists or txt_exists) else "新建"
        logger.info(f"  状态: {file_status} (ID: {page_id})")

        if download_and_save_content(page_id, title, folder_path):
            logger.info(f"  ✓ 完成")
        else:
            logger.error(f"  ✗ 失败")

        time.sleep(0.3)

    return True


def test_single_page():
    """测试单个页面下载"""
    test_page_id = "mhs2w008wf14"
    test_url = CONTENT_URL_TEMPLATE.format(test_page_id)

    logger.info("=" * 60)
    logger.info("测试下载单个页面...")
    logger.info(f"页面ID: {test_page_id}")
    logger.info(f"URL: {test_url}")

    html_content = download_content_with_correct_encoding(test_url)

    if html_content:
        logger.info("下载成功！前500字符预览：")
        logger.info("-" * 60)
        logger.info(html_content[:500])
        logger.info("-" * 60)

        plain_text = extract_text_from_content_html(html_content)
        logger.info("\n提取的纯文本预览：")
        logger.info("-" * 60)
        logger.info(plain_text[:800] if len(plain_text) > 800 else plain_text)
        logger.info("-" * 60)
    else:
        logger.error("下载失败")

    return html_content is not None


def get_version_from_user():
    """获取用户输入的版本号"""
    global VERSION

    print("=" * 60)
    print("请输入版本号（用于文件命名）")
    print("预选项：")
    print("  1. 月之六")
    print("  2. 月之七")
    print("  3. 月之八")
    print("  4. 自定义输入")
    print("-" * 60)

    choice = input("请选择 (1/2/3/4，默认2): ").strip()

    if choice == '1':
        VERSION = "月之六"
    elif choice == '2':
        VERSION = "月之七"
    elif choice == '3':
        VERSION = "月之八"
    elif choice == '4':
        VERSION = input("请输入自定义版本号: ").strip()
        if not VERSION:
            VERSION = "月之七"
            print(f"未输入，使用默认版本号: {VERSION}")
    else:
        VERSION = "月之七"
        print(f"使用默认版本号: {VERSION}")

    print(f"当前版本号: {VERSION}")
    return VERSION


def show_help():
    """显示帮助信息"""
    print("\n" + "=" * 60)
    print("文件夹匹配规则说明：")
    print("=" * 60)
    print("1. 基于HTML中的DOM树结构提取层级")
    print("2. 使用padding-left值确定层级（30px=一级，42px=二级...）")
    print("3. 文件夹不添加数字前缀，直接使用标题名称")
    print("4. 同名但不同路径的文件夹会被正确区分")
    print("=" * 60)


def print_hierarchy_tree(items_with_hierarchy):
    """打印层级树状结构用于调试"""
    logger.info("\n" + "=" * 60)
    logger.info("目录树状结构预览：")
    logger.info("=" * 60)

    last_level = -1
    for item in items_with_hierarchy:
        level = item['level']
        title = item['title']
        indent = "    " * level + "├─ " if level > 0 else "├─ "
        if level == 0:
            logger.info(f"├─ {title}")
        else:
            logger.info(f"{indent}{title}")


# ==================== 主函数 ====================
def main():
    global VERSION, logger, CATALOG_TXT_FILE

    get_version_from_user()

    # 目录文件名带上版本号，便于对比脚本按版本号自动定位
    CATALOG_TXT_FILE = os.path.join(
        INPUT_FOLDER, f"【{VERSION}】目录链接提取结果_带层级.txt")

    init_logger()

    logger.info("=" * 60)
    logger.info("原神千星奇域·综合指南 - 目录提取与内容下载工具 v3 (基于DOM树结构)")
    logger.info("=" * 60)

    show_help()

    logger.info(f"源文件夹: {INPUT_FOLDER}")
    logger.info(f"输出文件夹: {OUTPUT_BASE_FOLDER}")

    # 查找HTML文件（优先使用月之七版本）
    html_files = list(Path(INPUT_FOLDER).glob('*月之七*.html')) + \
        list(Path(INPUT_FOLDER).glob('*.html'))

    # 去重
    seen = set()
    unique_files = []
    for f in html_files:
        if f.name not in seen:
            seen.add(f.name)
            unique_files.append(f)

    if not unique_files:
        logger.error(f"在 {INPUT_FOLDER} 中没有找到HTML文件")
        return

    logger.info(f"找到 {len(unique_files)} 个HTML文件")

    # 优先使用月之七的HTML文件
    target_file = None
    for f in unique_files:
        if '月之七' in f.name:
            target_file = f
            break

    if not target_file:
        target_file = unique_files[0]

    logger.info(f"使用目录文件: {target_file.name}")

    run_test = input("\n是否先测试单个页面下载？(y/n，默认n): ").strip().lower()
    if run_test == 'y':
        test_single_page()
        print("\n" + "=" * 60)
        continue_run = input("测试完成，是否继续批量处理？(y/n，默认y): ").strip().lower()
        if continue_run == 'n':
            logger.info("已退出")
            return
        print()

    # 提取目录项
    logger.info(f"正在提取目录结构...")
    items = extract_directory_from_html_dom(str(target_file))

    if not items:
        logger.error("未提取到任何目录项")
        return

    logger.info(f"提取到 {len(items)} 个目录项")

    # 构建层级路径
    items_with_hierarchy = build_title_hierarchy_from_items(items)
    logger.info(f"路径构建完成，共 {len(items_with_hierarchy)} 个唯一页面")

    # 打印树状结构
    print_hierarchy_tree(items_with_hierarchy)

    # 保存目录文件（用于调试）
    save_catalog_with_hierarchy(items_with_hierarchy, CATALOG_TXT_FILE)

    # 创建输出基础文件夹
    Path(OUTPUT_BASE_FOLDER).mkdir(parents=True, exist_ok=True)

    logger.info("\n" + "=" * 60)
    logger.info("开始下载页面内容...")
    logger.info(f"版本号: {VERSION}")
    logger.info("=" * 60)

    create_nested_folders_and_save(items_with_hierarchy, OUTPUT_BASE_FOLDER)

    logger.info("\n" + "=" * 60)
    logger.info("处理完成！")
    logger.info(f"目录文件: {CATALOG_TXT_FILE}")
    logger.info(f"页面内容保存在: {OUTPUT_BASE_FOLDER}")
    logger.info("=" * 60)


if __name__ == "__main__":
    main()
