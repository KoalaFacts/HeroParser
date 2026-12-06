<script setup vapor lang="ts">
import { useFixedWidth } from "../composables/useFixedWidth";

defineProps<{
  active: boolean;
}>();

const {
  fwInput,
  fwSpecs,
  fwDelimiter,
  fwIncludeHeader,
  fwOutputTitle,
  fwOutput,
  fwTime,
  fwCount,
  fwOutputKind,
  runFixedWidthParse,
  runFixedWidthWrite,
  runFixedWidthToCsv,
  runCsvToFixedWidth,
  loadFixedWidthSample,
  loadFixedWidthJsonSample,
  loadFixedWidthCsvSample,
  downloadFixedWidthOutput,
} = useFixedWidth();
</script>

<template>
  <div id="tab-fixedwidth" :class="['tab-content', { active }]">
    <div class="panel">
      <div class="panel-title">Fixed-Width Input &amp; Converter</div>
      <div class="form-group">
        <div class="preset-bar">
          <label for="fw-input">Fixed-Width, CSV, or JSON Input</label>
          <div class="preset-actions">
            <button class="btn-ghost" type="button" @click="loadFixedWidthSample">
              Fixed-Width Sample
            </button>
            <button class="btn-ghost" type="button" @click="loadFixedWidthJsonSample">
              JSON Sample
            </button>
            <button class="btn-ghost" type="button" @click="loadFixedWidthCsvSample">
              CSV Sample
            </button>
          </div>
        </div>
        <textarea
          id="fw-input"
          v-model="fwInput"
          placeholder="Alice     00030  95000.50Developer"
        ></textarea>
      </div>
      <div class="form-group">
        <label for="fw-specs">Column Ranges (JSON Spec: start, length, alignment, padChar)</label>
        <textarea id="fw-specs" v-model="fwSpecs" style="min-height: 130px"></textarea>
      </div>
      <div class="options-grid">
        <div class="form-group">
          <label for="fw-delimiter">CSV Delimiter (for Conversion)</label>
          <input type="text" id="fw-delimiter" v-model="fwDelimiter" maxlength="1" />
        </div>
        <div class="flex-center-gap margin-top-large">
          <input
            type="checkbox"
            id="fw-include-header"
            v-model="fwIncludeHeader"
            class="checkbox-custom"
          />
          <label for="fw-include-header" class="cursor-pointer">Include Header on Convert</label>
        </div>
      </div>
      <div class="options-grid">
        <button id="btn-fw-parse" class="btn" @click="runFixedWidthParse">
          Parse Fixed-Width
        </button>
        <button id="btn-fw-write" class="btn btn-secondary" @click="runFixedWidthWrite">
          Write Fixed-Width
        </button>
        <button id="btn-fw-to-csv" class="btn btn-secondary" @click="runFixedWidthToCsv">
          Fixed-Width &rarr; CSV
        </button>
        <button id="btn-csv-to-fw" class="btn btn-secondary" @click="runCsvToFixedWidth">
          CSV &rarr; Fixed-Width
        </button>
      </div>
    </div>
    <div class="panel">
      <div class="panel-header-row">
        <div class="panel-title">{{ fwOutputTitle }}</div>
        <button
          v-if="fwOutputKind === 'text' || fwOutputKind === 'csv'"
          id="btn-fw-download"
          class="btn btn-secondary btn-small"
          @click="downloadFixedWidthOutput"
        >
          Download {{ fwOutputKind === "csv" ? ".csv" : ".txt" }}
        </button>
      </div>
      <div class="output-container">
        <pre
          id="fw-output"
          :class="[
            'output-pre',
            { 'output-pre-nowrap': fwOutputKind === 'text' || fwOutputKind === 'csv' },
          ]"
          >{{ fwOutput }}</pre>
      </div>
      <div class="metrics-bar">
        <div>Elapsed: <span id="fw-metric-time" class="metric-value">{{ fwTime }}</span></div>
        <div>Records: <span id="fw-metric-count" class="metric-value">{{ fwCount }}</span></div>
      </div>
    </div>
  </div>
</template>
