import numpy as np


def get_ids_and_masks(tokenizer, text):
    """
    Return the input IDs and attention mask that "tokenizer" computes for "text",
    each as a batch of one sequence.
    """
    encoding = tokenizer.encode(text)
    input_ids = np.array([encoding.ids], dtype=np.int64)
    attention_masks = np.array([encoding.attention_mask], dtype=np.int64)
    return input_ids, attention_masks


def predict(ort_session, input_ids, attention_masks):
    """
    Run the ONNX model and return the predicted class for each sequence.
    Class 0 indicates text of good quality. Class 1 suggests that the text quality could be bad.
    """
    input_dict = {"input_ids": input_ids, "attention_mask": attention_masks}
    logits = ort_session.run(["logits"], input_dict)[0]
    return np.argmax(logits, axis=1).flatten()
