<script setup vapor lang="ts">
import { ref } from "vue";
import { useHtb } from "../composables/useHtb";

defineProps<{
  active: boolean;
}>();

const {
  htbCsvInput,
  htbDelimiter,
  htbHasHeader,
  htbDistinguishTemporal,
  htbFileInfo,
  htbError,
  htbOutputTitle,
  htbOutput,
  htbTime,
  htbCount,
  htbSizeSummary,
  hasHtbBytes,
  htbOutputKind,
  runCsvToHtb,
  runHtbToCsv,
  runHtbInspect,
  handleHtbSelect,
  handleHtbDrop,
  loadHtbSample,
  downloadHtb,
  downloadHtbCsv,
} = useHtb();

const htbFileInput = ref<HTMLInputElement | null>(null);
const openHtbPicker = () => htbFileInput.value?.click();
</script>

<template>
  <div id="tab-htb" :class="['tab-content', { active }]">
    <div class="panel">
      <div class="panel-title">HTB Binary Format (High-Throughput Tabular Binary)</div>
      <div class="form-group">
        <div class="preset-bar">
          <label for="htb-csv-input">Source CSV (Encoded Using Inferred Schema)</label>
          <div class="preset-actions">
            <button class="btn-ghost" type="button" @click="loadHtbSample">Reset Sample</button>
          </div>
        </div>
        <textarea id="htb-csv-input" v-model="htbCsvInput" style="min-height: 140px"></textarea>
      </div>

      <div class="options-grid">
        <div class="form-group">
          <label for="htb-delimiter">CSV Delimiter</label>
          <input type="text" id="htb-delimiter" v-model="htbDelimiter" maxlength="1" />
        </div>
        <div class="flex-column-gap" style="justify-content: flex-end">
          <div class="flex-center-gap">
            <input
              type="checkbox"
              id="htb-header"
              v-model="htbHasHeader"
              class="checkbox-custom"
            />
            <label for="htb-header" class="cursor-pointer">Has Header Row</label>
          </div>
          <div class="flex-center-gap">
            <input
              type="checkbox"
              id="htb-temporal"
              v-model="htbDistinguishTemporal"
              class="checkbox-custom"
            />
            <label for="htb-temporal" class="cursor-pointer">Distinguish Temporal Types</label>
          </div>
        </div>
      </div>

      <div
        id="htb-dropzone"
        class="dropzone dropzone-compact"
        @click="openHtbPicker"
        @dragover.prevent
        @drop.prevent="handleHtbDrop"
      >
        <span class="dropzone-icon">📦</span>
        <span class="dropzone-text"
          >Or upload an existing .htb binary file to inspect/decode</span
        >
        <span
          v-if="htbFileInfo"
          id="htb-file-info"
          class="dropzone-file-info"
          style="display: block"
          >{{ htbFileInfo }}</span
        >
        <input
          ref="htbFileInput"
          type="file"
          id="htb-file"
          accept=".htb"
          style="display: none"
          @change="handleHtbSelect"
        />
      </div>

      <div class="options-grid">
        <button id="btn-htb-encode" class="btn" @click="runCsvToHtb">
          Encode CSV &rarr; HTB
        </button>
        <button
          id="btn-htb-to-csv"
          class="btn btn-secondary"
          @click="runHtbToCsv"
          :disabled="!hasHtbBytes"
        >
          Decode HTB &rarr; CSV
        </button>
        <button
          id="btn-htb-inspect"
          class="btn btn-secondary"
          @click="runHtbInspect"
          :disabled="!hasHtbBytes"
        >
          Inspect HTB Schema
        </button>
        <button
          id="btn-htb-download"
          class="btn btn-secondary"
          @click="downloadHtb"
          :disabled="!hasHtbBytes"
        >
          Download .htb
        </button>
      </div>

      <div v-if="htbError" id="htb-error" class="alert-error" style="display: block">
        {{ htbError }}
      </div>
    </div>
    <div class="panel">
      <div class="panel-header-row">
        <div class="panel-title">{{ htbOutputTitle }}</div>
        <button
          v-if="htbOutputKind === 'csv'"
          id="btn-htb-csv-download"
          class="btn btn-secondary btn-small"
          @click="downloadHtbCsv"
        >
          Download .csv
        </button>
      </div>
      <div class="output-container">
        <pre id="htb-output" class="output-pre">{{ htbOutput }}</pre>
      </div>
      <div class="metrics-bar">
        <div>Elapsed: <span id="htb-metric-time" class="metric-value">{{ htbTime }}</span></div>
        <div>Records: <span id="htb-metric-count" class="metric-value">{{ htbCount }}</span></div>
        <div>
          Payload: <span id="htb-metric-size" class="metric-value">{{ htbSizeSummary }}</span>
        </div>
      </div>
    </div>
  </div>
</template>
