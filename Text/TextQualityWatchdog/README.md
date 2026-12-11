---
page_type: sample
languages:
- python
products:
- azure
- azure-cognitive-search
- azure-functions
name: Text quality watchdog sample skill for Foundry IQ (Azure AI Search)
description: "This custom skill uses a pretrained language model to flag low-quality text extracted during document cracking."
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/Text/TextQualityWatchdog/azuredeploy.json
---

# TextQualityWatchdog

This custom skill uses a pretrained language model to check the quality of text that Foundry IQ (Azure AI Search) extracts during document cracking. Well-formed text returns a `text_quality_warning` value of `0`. Corrupted or garbled text, such as text from low-quality scans or OCR errors, returns `1`. Add the value to your index to filter and review documents with low-quality text.

The model is a BERT classifier in ONNX format that runs inside the function app. The skill doesn't call any other service, so it doesn't need credentials or role assignments.

> [!NOTE]
> Earlier versions of this sample used the Azure Functions Python v1 programming model with anonymous access at `/api/Watchdog`. This version uses the Python v2 programming model and requires a function key at `/api/text-quality-watchdog`. Records with empty text now return a warning instead of a score, and invalid records return an error without failing the rest of the batch.

## Requirements

- Python 3.13 and Azure Functions v4 (Python v2 programming model). For local runs, install [Azure Functions Core Tools](https://learn.microsoft.com/azure/azure-functions/functions-run-local).
- The deployment package includes the 67-MB model in [Watchdog/Model](./Watchdog/Model). Each Python worker process loads the model on its first scoring request. Concurrent requests in that process wait for the same model to finish loading.

## Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FText%2FTextQualityWatchdog%2Fazuredeploy.json)

1. Optionally, train a model on your own dataset. See [Optional model customization](#optional-model-customization).
2. Deploy the Flex Consumption infrastructure (Python 3.13). The template creates the function app and its host storage.
3. Publish the code from this directory. Use the `functionAppName` deployment output. Flex Consumption installs `requirements.txt` with a remote build. The training notebook, training data, and [Util](./Watchdog/Util) scripts are excluded by `.funcignore`.

   ```bash
   func azure functionapp publish <function-app-name>
   ```

4. Call `/api/text-quality-watchdog` with a function key and the sample request below.

To run the tests locally, install `requirements.txt` in a virtual environment, and then run `python -m unittest discover -s tests -t .` from this directory.

## Sample input

When this skill is part of a skillset, Foundry IQ sends the extracted text of each document.

```json
{
    "values": [
        {
            "recordId": "0",
            "data": {
                "text": "The quarterly report shows that revenue grew by ten percent compared to last year."
            }
        },
        {
            "recordId": "1",
            "data": {
                "text": "w w w. di xi -b al le np re ss en .d e tr us t i n ex pe rie nc e 8seiter_slk_28_11 gb"
            }
        }
    ]
}
```

## Sample output

```json
{
    "values": [
        {
            "recordId": "0",
            "data": {
                "text_quality_warning": 0
            },
            "errors": [],
            "warnings": []
        },
        {
            "recordId": "1",
            "data": {
                "text_quality_warning": 1
            },
            "errors": [],
            "warnings": []
        }
    ]
}
```

The model scores the first 128 tokens of each document after it normalizes punctuation, whitespace, and case.

## Sample skillset integration

Add a custom Web API skill to your Foundry IQ skillset. Inputs and outputs should reflect your enrichment tree.

```json
{
    "@odata.type": "#Microsoft.Skills.Custom.WebApiSkill",
    "name": "watchdog",
    "description": "Determines the quality of text extracted from unstructured documents.",
    "context": "/document",
    "uri": "[AzureFunctionEndpointUrl]/api/text-quality-watchdog",
    "httpHeaders": { "x-functions-key": "[FunctionKey]" },
    "httpMethod": "POST",
    "timeout": "PT1M",
    "batchSize": 10,
    "inputs": [
        {
            "name": "text",
            "source": "/document/content"
        }
    ],
    "outputs": [
        {
            "name": "text_quality_warning",
            "targetName": "text_quality_warning"
        }
    ]
}
```

Map the output to an `Edm.Int32` index field with an output field mapping such as `{ "sourceFieldName": "/document/text_quality_warning", "targetFieldName": "text_quality_warning" }`.

## Optional model customization

The provided `watchdog_model.onnx` classifier was trained on 18,000 documents, half of which were synthetically generated to correct for class imbalance. The labels came from an out-of-vocabulary metric, so text that doesn't use common words often correlates with garbled text.

To train a model on your own dataset, which might use different labels, see the [sample notebook](./Watchdog/Model/TrainWatchdogModel.ipynb). The [Util folder](./Watchdog/Util) has scripts that help you build the dataset. These scripts need extra packages, such as `pandas`, that the function doesn't install.
