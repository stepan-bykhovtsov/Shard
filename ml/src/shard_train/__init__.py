"""Core, GPU-optional training pipeline package for fine-tuning Qwen3.5 on Shard."""

from shard_train.config import TrainConfig, load_train_config

__all__ = ["TrainConfig", "load_train_config"]
