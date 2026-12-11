import os
import re
from pathlib import Path
from bs4 import BeautifulSoup

def extract_links_with_hierarchy_from_html(file_path):
    """
    从HTML文件中提取所有链接和对应的文本，并计算层级缩进
    根据HTML中的 padding-left 样式或嵌套结构判断层级
    """
    links_with_level = []  # 存储 (text, url, level)
    try:
        with open(file_path, 'r', encoding='utf-8') as f:
            content = f.read()
        
        soup = BeautifulSoup(content, 'html.parser')
        
        # 查找左侧目录区域
        nav_container = soup.find('div', class_='tw-w-[274px]')
        
        if not nav_container:
            # 备用方案：查找所有包含 /detail/ 的链接
            all_links = soup.find_all('a', href=re.compile(r'/detail/'))
            for link in all_links:
                text = link.get_text(strip=True)
                href = link.get('href', '')
                if text and href:
                    if href.startswith('/'):
                        href = f"https://act.mihoyo.com{href}"
                    elif not href.startswith('http'):
                        href = f"https://act.mihoyo.com/ys/ugc/tutorial/{href}"
                    # 默认层级为0
                    links_with_level.append((text, href, 0))
            return links_with_level
        
        # 查找所有目录项（包含 a 标签的父容器）
        # 根据HTML结构，每个目录项是一个 div 包含 a 标签
        menu_items = nav_container.find_all('div', class_=re.compile(r'tw-mb-\[4px\]'))
        
        if not menu_items:
            # 如果找不到特定的div，直接找所有a标签
            all_links = nav_container.find_all('a', href=True)
            for link in all_links:
                text = link.get_text(strip=True)
                href = link.get('href', '')
                if text and href and '/detail/' in href:
                    if href.startswith('/'):
                        href = f"https://act.mihoyo.com{href}"
                    elif not href.startswith('http'):
                        href = f"https://act.mihoyo.com/ys/ugc/tutorial/{href}"
                    # 根据 padding-left 样式判断层级
                    style = link.find_parent('div', style=re.compile(r'padding-left'))
                    level = 0
                    if style:
                        style_str = style.get('style', '')
                        match = re.search(r'padding-left:\s*(\d+)px', style_str)
                        if match:
                            padding = int(match.group(1))
                            level = padding // 12  # 每级缩进约12px
                    links_with_level.append((text, href, level))
            return links_with_level
        
        # 遍历每个目录项，提取层级信息
        for item in menu_items:
            a_tag = item.find('a', href=True)
            if not a_tag:
                continue
            
            text = a_tag.get_text(strip=True)
            href = a_tag.get('href', '')
            
            if not text or not href or '/detail/' not in href:
                continue
            
            # 处理URL
            if href.startswith('/'):
                href = f"https://act.mihoyo.com{href}"
            elif not href.startswith('http'):
                href = f"https://act.mihoyo.com/ys/ugc/tutorial/{href}"
            
            # 根据 padding-left 样式判断层级
            style = item.get('style', '')
            match = re.search(r'padding-left:\s*(\d+)px', style)
            if match:
                padding = int(match.group(1))
                level = padding // 12  # 每级缩进约12px
            else:
                level = 0
            
            links_with_level.append((text, href, level))
                
    except Exception as e:
        print(f"处理文件 {file_path} 时出错: {e}")
    
    return links_with_level

def process_all_html_files(input_folder):
    """
    处理文件夹内所有HTML文件，提取链接及层级
    """
    all_links = []
    processed_files = []
    
    # 查找所有HTML文件
    html_files = list(Path(input_folder).glob('*.html')) + list(Path(input_folder).glob('*.htm'))
    
    if not html_files:
        print(f"在 {input_folder} 中没有找到HTML文件")
        return None, []
    
    print(f"找到 {len(html_files)} 个HTML文件")
    
    # 按文件名排序
    html_files.sort(key=lambda x: x.name)
    
    for html_file in html_files:
        print(f"正在处理: {html_file.name}")
        links = extract_links_with_hierarchy_from_html(html_file)
        if links:
            all_links.extend(links)
            processed_files.append(html_file.name)
            print(f"  提取到 {len(links)} 个链接")
    
    return all_links, processed_files

def save_links_with_hierarchy(links, output_file):
    """
    将链接保存为txt文件，保留层级缩进，移除多余空行
    """
    with open(output_file, 'w', encoding='utf-8') as f:
        f.write("=" * 80 + "\n")
        f.write("原神千星奇域·综合指南 - 目录链接提取结果\n")
        f.write("=" * 80 + "\n\n")
        
        # 去重：使用集合记录已出现的URL，保留首次出现时的顺序
        seen = set()
        unique_links = []
        for text, url, level in links:
            if url not in seen:
                seen.add(url)
                unique_links.append((text, url, level))
        
        f.write(f"总计 {len(unique_links)} 个页面\n\n")
        
        # 按原始顺序输出，根据层级添加缩进
        for idx, (text, url, level) in enumerate(unique_links, 1):
            # 计算缩进：每级缩进2个空格
            indent = "  " * level
            f.write(f"{idx:3d}. {indent}{text}\n")
            f.write(f"     {indent}链接: {url}\n\n")
        
        f.write("=" * 80 + "\n")
        f.write("提取完成\n")

def main():
    # 目标文件夹路径：本脚本所在的“综合指南”目录（基于脚本位置，不依赖绝对路径）
    input_folder = os.path.dirname(os.path.abspath(__file__))
    
    # 输出文件路径
    output_file = os.path.join(input_folder, "目录链接提取结果.txt")
    
    print("=" * 60)
    print("原神千星奇域·综合指南 - 目录链接提取工具")
    print("=" * 60)
    print(f"源文件夹: {input_folder}")
    print(f"输出文件: {output_file}")
    print()
    
    # 检查文件夹是否存在
    if not os.path.exists(input_folder):
        print(f"错误: 文件夹不存在 - {input_folder}")
        return
    
    # 处理所有HTML文件
    all_links, processed_files = process_all_html_files(input_folder)
    
    if not all_links:
        print("\n未提取到任何链接，请检查：")
        print("1. 文件夹内是否有HTML文件")
        print("2. HTML文件是否包含有效的目录链接结构")
        return
    
    print(f"\n共从 {len(processed_files)} 个文件中提取到 {len(all_links)} 个链接记录")
    
    # 保存结果（带层级缩进）
    save_links_with_hierarchy(all_links, output_file)
    
    print("\n处理完成！")
    print(f"已生成文件: {output_file}")

if __name__ == "__main__":
    main()