#!/usr/bin/env python3
# -*- coding: utf-8 -*-

import os
import sys
import json
from html_compare_tool_v8 import parse_html_file, SemanticBlock

def generate_semantic_block_output(blocks):
    """生成语义块输出格式"""
    output = []
    output.append("="*80)
    output.append(f"【月之七】语义块解析结果 - 职业页面")
    output.append(f"页面路径: 概念介绍\\高级概念\\职业")
    output.append(f"页面ID: mhodlcrpht3q")
    output.append("="*80)
    output.append("")
    
    for i, block in enumerate(blocks, 1):
        output.append(f"【语义块 {i}】")
        output.append(f"类型: {block.type}")
        
        # 添加位置信息
        if hasattr(block, 'position') and block.position:
            if 'absolute' in block.position:
                output.append(f"绝对位置: {block.position['absolute']}")
            if 'relative' in block.position:
                relative_info = []
                for key, value in block.position['relative'].items():
                    if isinstance(value, str) and len(value) > 30:
                        value = value[:30] + "..."
                    relative_info.append(f"{key}: {value}")
                output.append(f"相对位置: {', '.join(relative_info)}")
        
        if hasattr(block, 'level'):
            output.append(f"层级: {block.level}")
        
        if hasattr(block, 'number') and block.number:
            output.append(f"编号: {block.number}")
        
        if hasattr(block, 'content'):
            # 限制内容长度
            content = block.content[:500] if len(block.content) > 500 else block.content
            output.append(f"内容: {content}")
            if len(block.content) > 500:
                output.append(f"（内容已截断，完整长度: {len(block.content)} 字符）")
        
        if hasattr(block, 'html_content') and block.html_content:
            html_preview = block.html_content[:300] if len(block.html_content) > 300 else block.html_content
            output.append(f"HTML内容预览: {html_preview}")
            if len(block.html_content) > 300:
                output.append(f"（HTML内容已截断）")
        
        if hasattr(block, 'metadata') and block.metadata:
            output.append(f"元数据: {json.dumps(block.metadata, ensure_ascii=False, indent=2)}")
        
        if hasattr(block, 'rows'):
            output.append(f"表格行数: {len(block.rows)}")
            for j, row in enumerate(block.rows[:5], 1):  # 只显示前5行
                row_str = str(row)[:100] if len(str(row)) > 100 else str(row)
                output.append(f"  行{j}: {row_str}")
            if len(block.rows) > 5:
                output.append(f"  ...（共{len(block.rows)}行）")
        
        if hasattr(block, 'items'):
            output.append(f"列表项数: {len(block.items)}")
            for j, item in enumerate(block.items[:10], 1):
                item_str = item[:80] if len(item) > 80 else item
                output.append(f"  项{j}: {item_str}")
            if len(block.items) > 10:
                output.append(f"  ...（共{len(block.items)}项）")
        
        if hasattr(block, 'src'):
            output.append(f"图片地址: {block.src}")
            output.append(f"图片描述: {block.alt}")
        
        output.append("-"*80)
    
    # 添加统计信息
    output.append("")
    output.append("="*80)
    output.append("语义块统计信息")
    output.append("="*80)
    
    # 按类型统计
    type_counts = {}
    for block in blocks:
        block_type = block.type
        type_counts[block_type] = type_counts.get(block_type, 0) + 1
    
    output.append(f"总语义块数: {len(blocks)}")
    output.append("")
    output.append("按类型分布:")
    for block_type, count in sorted(type_counts.items()):
        output.append(f"  {block_type}: {count} 个")
    
    return '\n'.join(output)

def main():
    # 配置：默认解析“职业”页面，也可用命令行传入任意 *_content_原始.html 路径
    script_dir = os.path.dirname(os.path.abspath(__file__))            # ...\综合指南\文档对比
    project_root = os.path.dirname(os.path.dirname(script_dir))        # ...\更新日志内容对比
    page_html_path = (sys.argv[1] if len(sys.argv) > 1 else
                      os.path.join(project_root, '页面内容', '概念介绍', '高级概念', '职业',
                                   '「月之七」mhodlcrpht3q_content_原始.html'))
    output_file = os.path.join(script_dir, '职业_语义块结果.txt')
    
    print(f"正在解析职业页面的语义块...")
    print(f"页面文件: {page_html_path}")
    
    # 解析语义块
    blocks, text, images, raw_html = parse_html_file(page_html_path)
    
    print(f"解析完成，共 {len(blocks)} 个语义块")
    
    # 生成输出
    output = generate_semantic_block_output(blocks)
    
    # 保存结果
    with open(output_file, 'w', encoding='utf-8') as f:
        f.write(output)
    
    print(f"\n语义块结果已保存到: {output_file}")

if __name__ == "__main__":
    main()
