"""What train.sh trains with: `config.py <name> <near misses> <steps>`, written to /w/trained/<name>.yaml."""

import sys

import yaml

name, near, steps = sys.argv[1], sys.argv[2], int(sys.argv[3])


def features(folder: str, weight: float, truth: bool = False, cut: str = "random") -> dict:
    return {"features_dir": folder, "sampling_weight": weight, "penalty_weight": 1.0, "truth": truth,
            "truncation_strategy": cut, "type": "mmap"}


with open(f"/w/trained/{name}.yaml", "w") as file:
    yaml.dump({
        "window_step_ms": 10,
        "train_dir": f"/w/trained/{name}",
        "batch_size": 128,
        # Long enough for the phrase said slowly.
        "clip_duration_ms": 1500,
        "features": [
            features(f"/w/features/{name}", 3.0, truth=True, cut="truncate_start"),
            features(f"/w/features/{near}", 5.0, cut="truncate_start"),
            features("/w/neg/speech", 10.0),
            features("/w/neg/dinner_party", 10.0),
            features("/w/neg/no_speech", 5.0),
            # Never trained on: it's what says how often it wakes by mistake.
            features("/w/neg/dinner_party_eval", 0.0, cut="split"),
        ],
        "training_steps": [steps * 3 // 4, steps // 4],
        "learning_rates": [0.001, 0.0002],
        "positive_class_weight": [1, 1],
        # Waking by mistake counts for more than missing one.
        "negative_class_weight": [20, 20],
        "mix_up_augmentation_prob": [0.0],
        "freq_mix_augmentation_prob": [0.0],
        "time_mask_max_size": [5],
        "time_mask_count": [1],
        "freq_mask_max_size": [3],
        "freq_mask_count": [1],
        "eval_step_interval": 1000,
        "target_minimization": 0.9,
        "minimization_metric": None,
        "maximization_metric": "average_viable_recall",
    }, file)
