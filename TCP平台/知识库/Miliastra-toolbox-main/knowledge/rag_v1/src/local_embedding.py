"""
本地嵌入模型（完全离线，不需要任何 API key）。

默认使用 BAAI/bge-small-zh-v1.5（中文检索，512 维）。
输出做 L2 归一化，这样 Chroma 默认的 L2 距离满足：
    similarity = 1 - distance / 2 = 余弦相似度
与 skill/service.py 里的相似度换算保持一致。

首次调用会下载模型权重（约 95MB）。huggingface.co 在部分网络不可达，
因此默认走 hf-mirror.com，可用环境变量 HF_ENDPOINT 覆盖。
"""

import os
import threading
from typing import List

# 必须在导入 sentence_transformers / huggingface_hub 之前设置
os.environ.setdefault("HF_ENDPOINT", os.getenv("HF_ENDPOINT") or "https://hf-mirror.com")
os.environ.setdefault("HF_HUB_DISABLE_TELEMETRY", "1")

DEFAULT_MODEL_NAME = os.getenv("LOCAL_EMBEDDING_MODEL", "BAAI/bge-small-zh-v1.5")
DEFAULT_DEVICE = os.getenv("LOCAL_EMBEDDING_DEVICE", "cpu")
DEFAULT_BATCH_SIZE = int(os.getenv("LOCAL_EMBEDDING_BATCH_SIZE", "16"))

_model = None
_model_lock = threading.Lock()


def get_model():
    """惰性加载并缓存模型（首次调用才 import torch / 下载权重）。"""
    global _model
    if _model is None:
        with _model_lock:
            if _model is None:
                from sentence_transformers import SentenceTransformer

                _model = SentenceTransformer(DEFAULT_MODEL_NAME, device=DEFAULT_DEVICE)
    return _model


def embed_texts(texts: List[str]) -> List[List[float]]:
    """批量嵌入，返回归一化后的向量列表。"""
    if not texts:
        return []
    model = get_model()
    vectors = model.encode(
        texts,
        normalize_embeddings=True,
        convert_to_numpy=True,
        batch_size=DEFAULT_BATCH_SIZE,
        show_progress_bar=False,
    )
    return [vector.tolist() for vector in vectors]


def embed_query(text: str) -> List[float]:
    """单条查询嵌入。"""
    return embed_texts([text])[0]
