<script setup vapor lang="ts">
import { useJsonl } from "../composables/useJsonl";

defineProps<{
  active: boolean;
}>();

const {
  jsonlInput,
  jsonlInputFormat,
  jsonlDelimiter,
  jsonlOutputTitle,
  jsonlOutput,
  jsonlTime,
  jsonlCount,
  jsonlOutputKind,
  runJsonlParse,
  runJsonlToCsv,
  runJsonlWrite,
  loadJsonlSample,
  loadJsonArrayPreset,
  downloadJsonlOutput,
} = useJsonl();
</script>

<template>
  <div id="tab-jsonl" :class="['tab-content', { active }]">
    <div class="panel">
      <div class="panel-title">JSONL (JSON Lines) Input &amp; Converter</div>
      <div class="form-group">
        <div class="preset-bar">
          <label for="jsonl-input">JSONL Text or JSON Array Input</label>
          <div class="preset-actions">
            <button class="btn-ghost" type="button" @click="loadJsonlSample">JSONL Sample</button>
            <button class="btn-ghost" type="button" @click="loadJsonArrayPreset">
              JSON Array Preset
            </button>
          </div>
        </div>
        <textarea
          id="jsonl-input"
          v-model="jsonlInput"
          placeholder='{"id":1,"name":"Alice"}'
        ></textarea>
      </div>
      <div class="options-grid">
        <div class="form-group">
          <label for="jsonl-input-format">Write Input Format</label>
          <select id="jsonl-input-format" v-model="jsonlInputFormat">
            <option value="jsonl">JSONL Lines</option>
            <option value="json-array">JSON Array</option>
          </select>
        </div>
        <div class="form-group">
          <label for="jsonl-delimiter">CSV Delimiter (for JSONL &rarr; CSV)</label>
          <input type="text" id="jsonl-delimiter" v-model="jsonlDelimiter" maxlength="1" />
        </div>
      </div>
      <div class="options-grid">
        <button id="btn-jsonl-parse" class="btn" @click="runJsonlParse">Parse JSONL</button>
        <button id="btn-jsonl-to-csv" class="btn btn-secondary" @click="runJsonlToCsv">
          JSONL &rarr; CSV
        </button>
        <button id="btn-jsonl-write" class="btn btn-secondary" @click="runJsonlWrite">
          Write JSONL
        </button>
      </div>
    </div>
    <div class="panel">
      <div class="panel-header-row">
        <div class="panel-title">{{ jsonlOutputTitle }}</div>
        <button
          v-if="jsonlOutputKind === 'csv' || jsonlOutputKind === 'jsonl'"
          id="btn-jsonl-download"
          class="btn btn-secondary btn-small"
          @click="downloadJsonlOutput"
        >
          Download {{ jsonlOutputKind === "csv" ? ".csv" : ".jsonl" }}
        </button>
      </div>
      <div class="output-container">
        <pre id="jsonl-output" class="output-pre">{{ jsonlOutput }}</pre>
      </div>
      <div class="metrics-bar">
        <div>
          Elapsed: <span id="jsonl-metric-time" class="metric-value">{{ jsonlTime }}</span>
        </div>
        <div>
          Records: <span id="jsonl-metric-count" class="metric-value">{{ jsonlCount }}</span>
        </div>
      </div>
    </div>
  </div>
</template>
