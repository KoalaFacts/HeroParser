<script setup vapor lang="ts">
import { useCsv } from "../composables/useCsv";

defineProps<{
  active: boolean;
}>();

const {
  csvInput,
  csvDelimiter,
  csvHasHeader,
  csvDistinguishTemporal,
  csvOutputTitle,
  csvOutput,
  csvTime,
  csvCount,
  csvOutputKind,
  runCsvParse,
  runCsvWrite,
  runCsvDelimiterDetect,
  runCsvValidate,
  runCsvInferSchema,
  runCsvRepairLlm,
  runCsvToJsonl,
  loadCsvSample,
  loadLlmSample,
  downloadCsvOutput,
} = useCsv();
</script>

<template>
  <div id="tab-csv" :class="['tab-content', { active }]">
    <div class="panel">
      <div class="panel-title">CSV Input</div>
      <div class="form-group">
        <div class="preset-bar">
          <label for="csv-input">CSV Text or JSON Array Input</label>
          <div class="preset-actions">
            <button class="btn-ghost" type="button" @click="loadCsvSample">
              Load Sample CSV
            </button>
            <button class="btn-ghost" type="button" @click="loadLlmSample">
              Load Messy LLM CSV
            </button>
          </div>
        </div>
        <textarea id="csv-input" v-model="csvInput" placeholder="Name,Age,Role"></textarea>
      </div>
      <div class="options-grid">
        <div class="form-group">
          <label for="csv-delimiter">Delimiter</label>
          <input type="text" id="csv-delimiter" v-model="csvDelimiter" maxlength="1" />
        </div>
        <div class="flex-column-gap" style="justify-content: flex-end">
          <div class="flex-center-gap">
            <input
              type="checkbox"
              id="csv-header"
              v-model="csvHasHeader"
              class="checkbox-custom"
            />
            <label for="csv-header" class="cursor-pointer">Has Header Row</label>
          </div>
          <div class="flex-center-gap">
            <input
              type="checkbox"
              id="csv-temporal"
              v-model="csvDistinguishTemporal"
              class="checkbox-custom"
            />
            <label for="csv-temporal" class="cursor-pointer">Distinguish Temporal Types</label>
          </div>
        </div>
      </div>
      <div class="options-grid">
        <button id="btn-csv-parse" class="btn" @click="runCsvParse">Parse CSV</button>
        <button id="btn-csv-write" class="btn btn-secondary" @click="runCsvWrite">
          Write / Format CSV
        </button>
        <button id="btn-csv-detect" class="btn btn-secondary" @click="runCsvDelimiterDetect">
          Detect Delimiter
        </button>
        <button id="btn-csv-validate" class="btn btn-secondary" @click="runCsvValidate">
          Validate CSV
        </button>
        <button id="btn-csv-schema" class="btn btn-secondary" @click="runCsvInferSchema">
          Infer Schema
        </button>
        <button id="btn-csv-repair" class="btn btn-secondary" @click="runCsvRepairLlm">
          Repair LLM CSV
        </button>
        <button id="btn-csv-to-jsonl" class="btn btn-secondary" @click="runCsvToJsonl">
          CSV &rarr; JSONL
        </button>
      </div>
    </div>
    <div class="panel">
      <div class="panel-header-row">
        <div class="panel-title">{{ csvOutputTitle }}</div>
        <button
          v-if="csvOutputKind === 'csv' || csvOutputKind === 'jsonl'"
          id="btn-csv-download"
          class="btn btn-secondary btn-small"
          @click="downloadCsvOutput"
        >
          Download {{ csvOutputKind === "jsonl" ? ".jsonl" : ".csv" }}
        </button>
      </div>
      <div class="output-container">
        <pre id="csv-output" class="output-pre">{{ csvOutput }}</pre>
      </div>
      <div class="metrics-bar">
        <div>Elapsed: <span id="csv-metric-time" class="metric-value">{{ csvTime }}</span></div>
        <div>Records: <span id="csv-metric-count" class="metric-value">{{ csvCount }}</span></div>
      </div>
    </div>
  </div>
</template>
