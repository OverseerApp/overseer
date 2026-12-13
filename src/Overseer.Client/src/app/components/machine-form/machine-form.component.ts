import { Component, computed, effect, input } from '@angular/core';
import { ReactiveFormsModule, UntypedFormControl, UntypedFormGroup, Validators } from '@angular/forms';
import { I18NextPipe } from 'angular-i18next';
import { MachineMetadata } from '../../models/machine-metadata.model';
import { Machine, machineInputOptions, machineInputProperties, MachineInputProperty } from '../../models/machine.model';

export type FormFieldDescriptor = {
  propertyName: string;
  displayName: string;
  description?: string;
  isSensitive: boolean;
  isInPropertiesGroup: boolean;
  disabled?: boolean;
  options?: string[];
};

@Component({
  selector: 'app-machine-form',
  templateUrl: './machine-form.component.html',
  imports: [ReactiveFormsModule, I18NextPipe],
})
export class MachineFormComponent {
  mode = input.required<'create' | 'edit'>();
  machineMetadata = input.required<MachineMetadata[]>();
  machine = input<Machine | undefined>();
  form = input<UntypedFormGroup>();

  formFields = computed<FormFieldDescriptor[]>(() => {
    const metadata = this.machineMetadata();
    const mode = this.mode();
    if (!metadata) return [];

    const metadataPropertyNames = new Set(metadata.map((m) => m.propertyName));
    const fields: FormFieldDescriptor[] = [];

    // Add machineInputProperties not covered by metadata
    machineInputProperties.forEach((key) => {
      if (!metadataPropertyNames.has(key)) {
        fields.push({
          propertyName: key,
          displayName: key,
          isSensitive: false,
          isInPropertiesGroup: false,
          disabled: false,
          options: machineInputOptions[key as MachineInputProperty] ?? undefined,
        });
      }
    });

    // Add visible, non-ignored metadata properties
    metadata.forEach((m) => {
      var supportsSetup = m.displayType === 'Both' || m.displayType === 'SetupOnly';
      var supportsUpdate = m.displayType === 'Both' || m.displayType === 'UpdateOnly';

      if (!m.isIgnored) {
        if (mode === 'create' && !supportsSetup) return;

        fields.push({
          propertyName: m.propertyName,
          displayName: m.displayName ?? m.propertyName,
          description: m.description,
          isSensitive: m.isSensitive,
          disabled: mode === 'edit' && !supportsUpdate,
          isInPropertiesGroup: !machineInputProperties.includes(m.propertyName as MachineInputProperty),
          options: machineInputProperties.includes(m.propertyName as MachineInputProperty)
            ? (machineInputOptions[m.propertyName as MachineInputProperty] ?? undefined)
            : m.options,
        });
      }
    });

    return fields;
  });

  /** Controls this component added, removed again whenever the form is rebuilt for another machine type. */
  private ownedControls: string[] = [];

  constructor() {
    effect(() => {
      const form = this.form();
      const metadata = this.machineMetadata();
      const mode = this.mode();
      const machine = this.machine();

      if (!form) return;
      if (!metadata) return;
      if (mode === 'edit' && !machine) return;

      // The form outlives a machine type change, so controls from the previous type must go. Leaving
      // them would keep hidden required fields (and the old properties group) and the form would never
      // become valid. Values the user already typed into shared fields such as the name are kept.
      const previousValues: Record<string, unknown> = {};
      this.ownedControls.forEach((name) => {
        previousValues[name] = form.get(name)?.value;
        form.removeControl(name, { emitEvent: false });
      });
      this.ownedControls = [];

      const setControl = (name: string, control: UntypedFormControl | UntypedFormGroup) => {
        form.setControl(name, control, { emitEvent: false });
        this.ownedControls.push(name);
      };

      const metadataPropertyNames = new Set(metadata.map((m) => m.propertyName));

      // Add controls for the standard machine inputs the plugin does not describe itself. Only the
      // name is required; a machine does not need a webcam.
      machineInputProperties.forEach((key) => {
        if (!metadataPropertyNames.has(key as string)) {
          const value = machine?.[key] ?? previousValues[key] ?? (key === 'webcamOrientation' ? 'Default' : null);
          setControl(key as string, new UntypedFormControl(value, key === 'name' ? Validators.required : null));
        }
      });

      // Add controls for metadata properties
      const propertiesGroup = new UntypedFormGroup({});
      setControl('properties', propertiesGroup);

      metadata.forEach((metadata) => {
        var supportsSetup = metadata.displayType === 'Both' || metadata.displayType === 'SetupOnly';
        var supportsUpdate = metadata.displayType === 'Both' || metadata.displayType === 'UpdateOnly';

        if (!metadata.isIgnored) {
          if (mode === 'create' && !supportsSetup) return;

          const propertyName = metadata.propertyName;
          var control = new UntypedFormControl(this.getValue(propertyName), metadata.isRequired ? Validators.required : null);
          if (mode === 'edit' && !supportsUpdate) {
            control.disable();
          }

          if (machineInputProperties.includes(metadata.propertyName as MachineInputProperty)) {
            setControl(propertyName, control);
          } else {
            propertiesGroup.addControl(propertyName, control);
          }
        }
      });

      form.updateValueAndValidity();
    });
  }

  private getValue(propertyName: string) {
    const machine = this.machine();
    if (!machine) return null;

    if (propertyName in machine) {
      return machine[propertyName as keyof Machine] ?? null;
    }

    return machine.properties?.[propertyName] ?? null;
  }
}
