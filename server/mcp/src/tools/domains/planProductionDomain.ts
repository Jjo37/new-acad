import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";
import { JobLaunchResponseSchema } from "./sharedSchemas.js";

// 2026-12-24: publishSheetPdf 直接调用也自动进后台 job → 响应可为结果形状，或 { jobId, state } 启动信封。
const SheetPublishPdfOrJobResponseSchema = z.union([
  z.object({ outputPath: z.string(), sheetsPublished: z.number(), published: z.boolean() }),
  JobLaunchResponseSchema,
]);

const SheetSummarySchema = z.object({
  name: z.string(),
  number: z.string(),
  handle: z.string(),
  layoutName: z.string().nullable(),
});

const SheetSetSummarySchema = z.object({
  name: z.string(),
  handle: z.string(),
  description: z.string().nullable(),
  sheetCount: z.number(),
});

const SheetDetailSchema = z.object({
  name: z.string(),
  number: z.string(),
  handle: z.string(),
  layoutName: z.string().nullable(),
  viewportScale: z.number().nullable(),
  alignmentName: z.string().nullable(),
  profileName: z.string().nullable(),
  titleBlock: z.string().nullable(),
});

const GenericPlanProductionResponseSchema = z.object({}).passthrough();

const canonicalPlanProductionInputShape = {
  action: z.enum([
    "sheet_set_list",
    "sheet_set_get_info",
    "sheet_set_create",
    "sheet_add",
    "sheet_get_properties",
    "sheet_set_title_block",
    "plan_profile_sheet_update_alignment",
    "sheet_view_create",
    "sheet_view_set_scale",
    "sheet_publish_pdf",
    "sheet_set_export",
  ]),
  name: z.string().optional(),
  description: z.string().optional(),
  sheetSetName: z.string().optional(),
  sheetName: z.string().optional(),
  sheetNumber: z.string().optional(),
  layoutName: z.string().optional(),
  titleBlockPath: z.string().optional(),
  alignmentName: z.string().optional(),
  profileName: z.string().optional(),
  sheetTemplatePath: z.string().optional(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  viewScale: z.number().optional(),
  viewName: z.string().optional(),
  centerX: z.number().optional(),
  centerY: z.number().optional(),
  width: z.number().optional(),
  height: z.number().optional(),
  scale: z.number().optional(),
  viewportHandle: z.string().optional(),
  layoutNames: z.array(z.string()).optional(),
  outputPath: z.string().optional(),
  overwrite: z.boolean().optional(),
  plotStyleTable: z.string().optional(),
  paperSize: z.string().optional(),
};

const SheetSetListArgsSchema = z.object({
  action: z.literal("sheet_set_list"),
});

const SheetSetGetInfoArgsSchema = z.object({
  action: z.literal("sheet_set_get_info"),
  name: z.string(),
});

const SheetSetCreateArgsSchema = z.object({
  action: z.literal("sheet_set_create"),
  name: z.string(),
  description: z.string().optional(),
});

const SheetAddArgsSchema = z.object({
  action: z.literal("sheet_add"),
  sheetSetName: z.string(),
  sheetName: z.string(),
  sheetNumber: z.string().optional(),
  layoutName: z.string().optional(),
});

const SheetGetPropertiesArgsSchema = z.object({
  action: z.literal("sheet_get_properties"),
  sheetSetName: z.string(),
  sheetName: z.string(),
});

const SheetSetTitleBlockArgsSchema = z.object({
  action: z.literal("sheet_set_title_block"),
  sheetSetName: z.string(),
  sheetName: z.string(),
  titleBlockPath: z.string(),
});

const PlanProfileSheetCreateArgsSchema = z.object({
  action: z.literal("plan_profile_sheet_create"),
  sheetSetName: z.string(),
  alignmentName: z.string(),
  profileName: z.string().optional(),
  sheetTemplatePath: z.string().optional(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  viewScale: z.number().optional(),
});

const PlanProfileSheetUpdateAlignmentArgsSchema = z.object({
  action: z.literal("plan_profile_sheet_update_alignment"),
  sheetSetName: z.string(),
  sheetName: z.string(),
  alignmentName: z.string(),
  profileName: z.string().optional(),
});

const SheetViewCreateArgsSchema = z.object({
  action: z.literal("sheet_view_create"),
  layoutName: z.string(),
  viewName: z.string().optional(),
  centerX: z.number().optional(),
  centerY: z.number().optional(),
  width: z.number().optional(),
  height: z.number().optional(),
  scale: z.number().optional(),
});

const SheetViewSetScaleArgsSchema = z.object({
  action: z.literal("sheet_view_set_scale"),
  layoutName: z.string(),
  viewportHandle: z.string().optional(),
  scale: z.number().positive(),
});

const SheetPublishPdfArgsSchema = z.object({
  action: z.literal("sheet_publish_pdf"),
  layoutNames: z.array(z.string()).min(1),
  outputPath: z.string(),
  overwrite: z.boolean().optional(),
  plotStyleTable: z.string().optional(),
  paperSize: z.string().optional(),
});

const SheetSetExportArgsSchema = z.object({
  action: z.literal("sheet_set_export"),
  sheetSetName: z.string(),
  outputPath: z.string(),
  overwrite: z.boolean().optional(),
  plotStyleTable: z.string().optional(),
});

export const PLAN_PRODUCTION_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "plan_production",
  actions: {
    sheet_set_list: {
      action: "sheet_set_list",
      inputSchema: SheetSetListArgsSchema,
      responseSchema: z.object({ sheetSets: z.array(SheetSetSummarySchema) }),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listSheetSets"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listSheetSets", {}),
      ),
    },
    sheet_set_get_info: {
      action: "sheet_set_get_info",
      inputSchema: SheetSetGetInfoArgsSchema,
      responseSchema: z.object({
        name: z.string(),
        handle: z.string(),
        description: z.string().nullable(),
        sheets: z.array(SheetSummarySchema),
      }),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSheetSetInfo"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSheetSetInfo", { name: args.name }),
      ),
    },
    sheet_set_create: {
      action: "sheet_set_create",
      inputSchema: SheetSetCreateArgsSchema,
      responseSchema: z.object({ name: z.string(), handle: z.string(), created: z.boolean() }),
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSheetSet"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSheetSet", {
          name: args.name,
          description: args.description,
        }),
      ),
    },
    sheet_add: {
      action: "sheet_add",
      inputSchema: SheetAddArgsSchema,
      responseSchema: z.object({ name: z.string(), number: z.string(), handle: z.string(), added: z.boolean() }),
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addSheet"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addSheet", {
          sheetSetName: args.sheetSetName,
          sheetName: args.sheetName,
          sheetNumber: args.sheetNumber,
          layoutName: args.layoutName,
        }),
      ),
    },
    sheet_get_properties: {
      action: "sheet_get_properties",
      inputSchema: SheetGetPropertiesArgsSchema,
      responseSchema: SheetDetailSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSheetProperties"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSheetProperties", {
          sheetSetName: args.sheetSetName,
          sheetName: args.sheetName,
        }),
      ),
    },
    sheet_set_title_block: {
      action: "sheet_set_title_block",
      inputSchema: SheetSetTitleBlockArgsSchema,
      responseSchema: z.object({ sheetName: z.string(), titleBlock: z.string(), updated: z.boolean() }),
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setSheetTitleBlock"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setSheetTitleBlock", {
          sheetSetName: args.sheetSetName,
          sheetName: args.sheetName,
          titleBlockPath: args.titleBlockPath,
        }),
      ),
    },
    plan_profile_sheet_create: {
      action: "plan_profile_sheet_create",
      inputSchema: PlanProfileSheetCreateArgsSchema,
      responseSchema: z.object({
        sheetName: z.string(),
        handle: z.string(),
        alignmentName: z.string(),
        profileName: z.string().nullable(),
        created: z.boolean(),
      }),
      capabilities: ["create", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createPlanProfileSheet"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createPlanProfileSheet", {
          sheetSetName: args.sheetSetName,
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          sheetTemplatePath: args.sheetTemplatePath,
          startStation: args.startStation,
          endStation: args.endStation,
          viewScale: args.viewScale,
        }),
      ),
    },
    plan_profile_sheet_update_alignment: {
      action: "plan_profile_sheet_update_alignment",
      inputSchema: PlanProfileSheetUpdateAlignmentArgsSchema,
      responseSchema: z.object({ sheetName: z.string(), alignmentName: z.string(), updated: z.boolean() }),
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["updatePlanProfileSheetAlignment"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("updatePlanProfileSheetAlignment", {
          sheetSetName: args.sheetSetName,
          sheetName: args.sheetName,
          alignmentName: args.alignmentName,
          profileName: args.profileName,
        }),
      ),
    },
    sheet_view_create: {
      action: "sheet_view_create",
      inputSchema: SheetViewCreateArgsSchema,
      responseSchema: z.object({ handle: z.string(), layoutName: z.string(), scale: z.number().nullable(), created: z.boolean() }),
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSheetView"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSheetView", {
          layoutName: args.layoutName,
          viewName: args.viewName,
          centerX: args.centerX,
          centerY: args.centerY,
          width: args.width,
          height: args.height,
          scale: args.scale,
        }),
      ),
    },
    sheet_view_set_scale: {
      action: "sheet_view_set_scale",
      inputSchema: SheetViewSetScaleArgsSchema,
      responseSchema: z.object({ handle: z.string(), scale: z.number(), updated: z.boolean() }),
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setSheetViewScale"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setSheetViewScale", {
          layoutName: args.layoutName,
          viewportHandle: args.viewportHandle,
          scale: args.scale,
        }),
      ),
    },
    sheet_publish_pdf: {
      action: "sheet_publish_pdf",
      inputSchema: SheetPublishPdfArgsSchema,
      responseSchema: SheetPublishPdfOrJobResponseSchema,
      capabilities: ["export", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["publishSheetPdf"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("publishSheetPdf", {
          layoutNames: args.layoutNames,
          outputPath: args.outputPath,
          overwrite: args.overwrite ?? false,
          plotStyleTable: args.plotStyleTable,
          paperSize: args.paperSize,
        }),
      ),
    },
    sheet_set_export: {
      action: "sheet_set_export",
      inputSchema: SheetSetExportArgsSchema,
      responseSchema: z.object({
        sheetSetName: z.string(),
        outputPath: z.string(),
        sheetsExported: z.number(),
        exported: z.boolean(),
      }),
      capabilities: ["export", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["exportSheetSet"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("exportSheetSet", {
          sheetSetName: args.sheetSetName,
          outputPath: args.outputPath,
          overwrite: args.overwrite ?? false,
          plotStyleTable: args.plotStyleTable,
        }),
      ),
    },
  },
  exposures: [
    {
      toolName: "civil3d_plan_production",
      displayName: "Civil 3D Plan Production",
      description: "图纸生产聚合工具：图纸集/图纸/发布 PDF",
      inputShape: canonicalPlanProductionInputShape,
      supportedActions: [
        "sheet_set_list",
        "sheet_set_get_info",
        "sheet_set_create",
        "sheet_add",
        "sheet_get_properties",
        "sheet_set_title_block",
        "plan_profile_sheet_update_alignment",
        "sheet_view_create",
        "sheet_view_set_scale",
        "sheet_publish_pdf",
        "sheet_set_export",
      ],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_sheet_set_list",
      displayName: "Civil 3D Sheet Set List",
      description: "查询图纸集列表",
      inputShape: {},
      supportedActions: ["sheet_set_list"],
      resolveAction: () => ({ action: "sheet_set_list", args: { action: "sheet_set_list" } }),
    },
    {
      toolName: "civil3d_sheet_set_get_info",
      displayName: "Civil 3D Sheet Set Get Info",
      description: "读取图纸集信息",
      inputShape: { name: z.string() },
      supportedActions: ["sheet_set_get_info"],
      resolveAction: (rawArgs) => ({ action: "sheet_set_get_info", args: { action: "sheet_set_get_info", name: rawArgs.name } }),
    },
    {
      toolName: "civil3d_sheet_set_create",
      displayName: "Civil 3D Sheet Set Create",
      description: "创建图纸集",
      inputShape: { name: z.string(), description: z.string().optional() },
      supportedActions: ["sheet_set_create"],
      resolveAction: (rawArgs) => ({
        action: "sheet_set_create",
        args: { action: "sheet_set_create", name: rawArgs.name, description: rawArgs.description },
      }),
    },
    {
      toolName: "civil3d_sheet_add",
      displayName: "Civil 3D Sheet Add",
      description: "添加图纸",
      inputShape: {
        sheetSetName: z.string(),
        sheetName: z.string(),
        sheetNumber: z.string().optional(),
        layoutName: z.string().optional(),
      },
      supportedActions: ["sheet_add"],
      resolveAction: (rawArgs) => ({
        action: "sheet_add",
        args: {
          action: "sheet_add",
          sheetSetName: rawArgs.sheetSetName,
          sheetName: rawArgs.sheetName,
          sheetNumber: rawArgs.sheetNumber,
          layoutName: rawArgs.layoutName,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_get_properties",
      displayName: "Civil 3D Sheet Get Properties",
      description: "读取图纸属性",
      inputShape: { sheetSetName: z.string(), sheetName: z.string() },
      supportedActions: ["sheet_get_properties"],
      resolveAction: (rawArgs) => ({
        action: "sheet_get_properties",
        args: { action: "sheet_get_properties", sheetSetName: rawArgs.sheetSetName, sheetName: rawArgs.sheetName },
      }),
    },
    {
      toolName: "civil3d_sheet_set_title_block",
      displayName: "Civil 3D Sheet Set Title Block",
      description: "设置标题栏",
      inputShape: { sheetSetName: z.string(), sheetName: z.string(), titleBlockPath: z.string() },
      supportedActions: ["sheet_set_title_block"],
      resolveAction: (rawArgs) => ({
        action: "sheet_set_title_block",
        args: {
          action: "sheet_set_title_block",
          sheetSetName: rawArgs.sheetSetName,
          sheetName: rawArgs.sheetName,
          titleBlockPath: rawArgs.titleBlockPath,
        },
      }),
    },
    {
      toolName: "civil3d_plan_profile_sheet_update_alignment",
      displayName: "Civil 3D Plan Profile Sheet Update Alignment",
      description: "更新平面/纵断图纸中的路线",
      inputShape: {
        sheetSetName: z.string(),
        sheetName: z.string(),
        alignmentName: z.string(),
        profileName: z.string().optional(),
      },
      supportedActions: ["plan_profile_sheet_update_alignment"],
      resolveAction: (rawArgs) => ({
        action: "plan_profile_sheet_update_alignment",
        args: {
          action: "plan_profile_sheet_update_alignment",
          sheetSetName: rawArgs.sheetSetName,
          sheetName: rawArgs.sheetName,
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_view_create",
      displayName: "Civil 3D Sheet View Create",
      description: "创建图纸视图",
      inputShape: {
        layoutName: z.string(),
        viewName: z.string().optional(),
        centerX: z.number().optional(),
        centerY: z.number().optional(),
        width: z.number().optional(),
        height: z.number().optional(),
        scale: z.number().optional(),
      },
      supportedActions: ["sheet_view_create"],
      resolveAction: (rawArgs) => ({
        action: "sheet_view_create",
        args: {
          action: "sheet_view_create",
          layoutName: rawArgs.layoutName,
          viewName: rawArgs.viewName,
          centerX: rawArgs.centerX,
          centerY: rawArgs.centerY,
          width: rawArgs.width,
          height: rawArgs.height,
          scale: rawArgs.scale,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_view_set_scale",
      displayName: "Civil 3D Sheet View Set Scale",
      description: "设置图纸视图比例",
      inputShape: {
        layoutName: z.string(),
        viewportHandle: z.string().optional(),
        scale: z.number().positive(),
      },
      supportedActions: ["sheet_view_set_scale"],
      resolveAction: (rawArgs) => ({
        action: "sheet_view_set_scale",
        args: {
          action: "sheet_view_set_scale",
          layoutName: rawArgs.layoutName,
          viewportHandle: rawArgs.viewportHandle,
          scale: rawArgs.scale,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_publish_pdf",
      displayName: "Civil 3D Sheet Publish PDF",
      description: "发布图纸集为 PDF",
      inputShape: {
        layoutNames: z.array(z.string()).min(1),
        outputPath: z.string(),
        overwrite: z.boolean().optional(),
        plotStyleTable: z.string().optional(),
        paperSize: z.string().optional(),
      },
      supportedActions: ["sheet_publish_pdf"],
      resolveAction: (rawArgs) => ({
        action: "sheet_publish_pdf",
        args: {
          action: "sheet_publish_pdf",
          layoutNames: rawArgs.layoutNames,
          outputPath: rawArgs.outputPath,
          overwrite: rawArgs.overwrite,
          plotStyleTable: rawArgs.plotStyleTable,
          paperSize: rawArgs.paperSize,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_set_export",
      displayName: "Civil 3D Sheet Set Export",
      description: "导出图纸集",
      inputShape: { sheetSetName: z.string(), outputPath: z.string(), overwrite: z.boolean().optional(), plotStyleTable: z.string().optional() },
      supportedActions: ["sheet_set_export"],
      resolveAction: (rawArgs) => ({
        action: "sheet_set_export",
        args: {
          action: "sheet_set_export",
          sheetSetName: rawArgs.sheetSetName,
          outputPath: rawArgs.outputPath,
          overwrite: rawArgs.overwrite,
          plotStyleTable: rawArgs.plotStyleTable,
        },
      }),
    },
  ],
};
