"""
配置管理模块
"""

import os
from typing import Optional, List
from dotenv import load_dotenv

# 加载环境变量
load_dotenv()

class Config:
    """应用配置类"""
    
    # OpenAI API 配置
    OPENAI_API_KEY: str = os.getenv("OPENAI_API_KEY", "")
    OPENAI_BASE_URL: str = os.getenv("OPENAI_BASE_URL", "https://api.openai.com/v1")
    
    # ChromaDB 配置（嵌入式模式）
    CHROMA_COLLECTION_NAME: str = os.getenv("CHROMA_COLLECTION_NAME", "guide_docs")
    
    # 应用配置
    LOG_LEVEL: str = os.getenv("LOG_LEVEL", "INFO")
    
    # RAG 配置 - 针对中文技术文档优化（按一级标题分块）
    TOP_K: int = int(os.getenv("TOP_K", "5"))  # 增加检索结果数量，获取更丰富上下文
    SIMILARITY_THRESHOLD: float = float(os.getenv("SIMILARITY_THRESHOLD", "0.3"))  # 降低阈值，适合技术概念检索
    MAX_CHUNK_SIZE: int = int(os.getenv("MAX_CHUNK_SIZE", "2048"))  # 增大chunk_size以保持一级标题内容完整性
    CHUNK_OVERLAP: int = int(os.getenv("CHUNK_OVERLAP", "200"))  # 增加重叠以保持上下文连贯性
    USE_H1_ONLY: bool = os.getenv("USE_H1_ONLY", "True").lower() == "true"  # 只按一级标题分块

    # 模型配置
    # EMBEDDING_BACKEND=local 时使用本地 sentence-transformers 模型，完全离线。
    EMBEDDING_BACKEND: str = os.getenv("EMBEDDING_BACKEND", "api").strip().lower()
    LOCAL_EMBEDDING_MODEL: str = os.getenv("LOCAL_EMBEDDING_MODEL", "BAAI/bge-small-zh-v1.5")
    EMBEDDING_MODEL: str = os.getenv("EMBEDDING_MODEL", "BAAI/bge-m3")  # 嵌入模型，默认BAAI/bge-m3
    CHAT_MODEL: str = os.getenv("CHAT_MODEL", "gpt-3.5-turbo")  # 对话模型，默认gpt-3.5-turbo
    
    # 文档路径配置 - 指向 Miliastra-knowledge 子目录
    KNOWLEDGE_ROOT_PATH: str = os.path.join(os.path.dirname(__file__), "..", "..", "..", "knowledge")
    _MK_ROOT: str = os.path.join(KNOWLEDGE_ROOT_PATH, "Miliastra-knowledge")

    # 官方文档目录（official/ 下所有子目录，CombinedRetriever 优先召回）
    GUIDE_DOCS_PATH: str = os.path.join(_MK_ROOT, "official", "guide")
    TUTORIAL_DOCS_PATH: str = os.path.join(_MK_ROOT, "official", "tutorial")
    OFFICIAL_FAQ_DOCS_PATH: str = os.path.join(_MK_ROOT, "official", "faq")

    # 用户内容目录（CombinedRetriever 补足召回）
    BBS_DOCS_PATH: str = os.path.join(_MK_ROOT, "bbs")
    USER_DOCS_PATH: str = os.path.join(_MK_ROOT, "user")

    # init 时嵌入的知识源列表
    # 每项为 (目录路径, 可选的文件名前缀过滤)
    # 前缀过滤为 None 时加载目录下所有 .md 文件
    KNOWLEDGE_SOURCE_DIRS: list = [
        (GUIDE_DOCS_PATH, None),
        (TUTORIAL_DOCS_PATH, None),
        (OFFICIAL_FAQ_DOCS_PATH, None),
        (BBS_DOCS_PATH, "bbs-faq"),  # 只嵌入 bbs-faq 开头的文件
        (USER_DOCS_PATH, None),
    ]
    
    # 向量库目录：默认在 rag_v1/db；可用 RAG_DB_DIR 指向纯 ASCII 路径。
    # chromadb 1.5.x 的 rust 绑定在 Windows 上无法从含中文的路径加载 hnsw 索引，
    # 因此本机通过 .env 指向 D:\miliastra-rag-db。
    KNOWLEDGE_BASE_PATH: str = os.getenv("RAG_DB_DIR") or os.path.join(os.path.dirname(__file__), "..", "db")
    
    @classmethod
    def validate(cls) -> bool:
        """验证配置是否正确：本地嵌入不需要任何 API key。"""
        if cls.EMBEDDING_BACKEND != "local" and not cls.OPENAI_API_KEY:
            raise ValueError("请设置 OPENAI_API_KEY 环境变量")
        return True
    

# 全局配置实例
config = Config()