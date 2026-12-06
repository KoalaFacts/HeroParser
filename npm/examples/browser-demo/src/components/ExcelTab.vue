<script setup vapor lang="ts">
import { ref } from "vue";
import { useExcel } from "../composables/useExcel";

defineProps<{
  active: boolean;
}>();

const {
  excelSheetName,
  excelSheetNames,
  excelHasHeader,
  excelJsonInput,
  excelFileInfo,
  excelError,
  excelOutputTitle,
  excelOutput,
  excelTime,
  excelCount,
  excelOutputKind,
  handleExcelSelect,
  handleExcelDrop,
  runExcelParse,
  selectExcelSheet,
  buildExcelFromJson,
  loadSampleExcel,
  loadMultiSheetSample,
  exportExcelToCsv,
  downloadSampleExcel,
  downloadExcelCsv,
} = useExcel();

const excelFileInput = ref<HTMLInputElement | null>(null);
const openExcelPicker = () => excelFileInput.value?.click();
</script>

<template>
  <div id="tab-excel" :class="['tab-content', { active }]">
    <div class="panel">
      <div class="panel-title">Excel (.xlsx) Read, Write &amp; Multi-Sheet</div>
      <div
        id="excel-dropzone"
        class="dropzone dropzone-compact"
        @click="openExcelPicker"
        @dragover.prevent
        @drop.prevent="handleExcelDrop"
      >
        <span class="dropzone-icon">📥</span>
        <span class="dropzone-text"
          >Drag and drop an Excel (.xlsx) file here, or click to browse</span
        >
        <span
          v-if="excelFileInfo"
          id="excel-file-info"
          class="dropzone-file-info"
          style="display: block"
          >{{ excelFileInfo }}</span
        >
        <input
          ref="excelFileInput"
          type="file"
          id="excel-file"
          accept=".xlsx"
          style="display: none"
          @change="handleExcelSelect"
        />
      </div>

      <div v-if="excelSheetNames.length > 0" class="form-group">
        <label>Detected Sheets (click to inspect)</label>
        <div class="sheet-pills">
          <button
            v-for="name in excelSheetNames"
            :key="name"
            type="button"
            :class="['sheet-pill', { active: excelSheetName === name }]"
            @click="selectExcelSheet(name)"
          >
            {{ name }}
          </button>
        </div>
      </div>

      <div class="options-grid">
        <div class="form-group">
          <label for="excel-sheet">Sheet Name (empty = first sheet)</label>
          <input type="text" id="excel-sheet" v-model="excelSheetName" placeholder="Sheet1" />
        </div>
        <div class="flex-center-gap margin-top-large">
          <input
            type="checkbox"
            id="excel-header"
            v-model="excelHasHeader"
            class="checkbox-custom"
          />
          <label for="excel-header" class="cursor-pointer">Has Header Row</label>
        </div>
      </div>

      <div class="form-group">
        <label for="excel-json-input">Editable JSON Records (for Building Custom .xlsx)</label>
        <textarea
          id="excel-json-input"
          v-model="excelJsonInput"
          style="min-height: 120px"
        ></textarea>
      </div>

      <div class="options-grid">
        <button
          class="btn"
          id="btn-parse-excel"
          @click="runExcelParse"
          :disabled="!excelFileInfo"
        >
          Parse Excel Sheet
        </button>
        <button class="btn btn-secondary" id="btn-excel-build" @click="buildExcelFromJson">
          Build .xlsx from JSON
        </button>
        <button class="btn btn-secondary" id="btn-sample-excel" @click="loadSampleExcel">
          Generate Sample (.xlsx)
        </button>
        <button class="btn btn-secondary" id="btn-excel-multisheet" @click="loadMultiSheetSample">
          Generate Multi-Sheet
        </button>
        <button
          class="btn btn-secondary"
          id="btn-excel-to-csv"
          @click="exportExcelToCsv"
          :disabled="!excelFileInfo"
        >
          Excel &rarr; CSV
        </button>
        <button
          class="btn btn-secondary"
          id="btn-download-excel"
          @click="downloadSampleExcel"
          :disabled="!excelFileInfo"
        >
          Download .xlsx
        </button>
      </div>
      <div v-if="excelError" id="excel-error" class="alert-error" style="display: block">
        {{ excelError }}
      </div>
    </div>
    <div class="panel">
      <div class="panel-header-row">
        <div class="panel-title">{{ excelOutputTitle }}</div>
        <button
          v-if="excelOutputKind === 'csv'"
          id="btn-excel-csv-download"
          class="btn btn-secondary btn-small"
          @click="downloadExcelCsv"
        >
          Download .csv
        </button>
      </div>
      <div class="output-container">
        <pre id="excel-output" class="output-pre">{{ excelOutput }}</pre>
      </div>
      <div class="metrics-bar">
        <div>
          Elapsed: <span id="excel-metric-time" class="metric-value">{{ excelTime }}</span>
        </div>
        <div>
          Records: <span id="excel-metric-count" class="metric-value">{{ excelCount }}</span>
        </div>
      </div>
    </div>
  </div>
</template>
